using System;
using System.Collections.Generic;
using DigitalStorage.AI;
using DigitalStorage.Components;
using RimWorld;
using Verse;
using Verse.AI;

namespace DigitalStorage.Core
{
    /// <summary>
    /// 通用存储读取底座的核心判定与延迟物化工具：
    /// 统一校验玩家派系/非囚犯权限、制作代理认领余量（<see cref="CraftIngredientClaims.FreeAmountOf"/>）、
    /// 跨图预约安全检查，以及任务启动时按需取物至脚下。
    /// </summary>
    internal static class UniversalStorageCore
    {
        internal static bool CanPawnUseCore(Pawn pawn)
        {
            if (pawn == null || pawn.Destroyed)
            {
                return false;
            }
            if (pawn.IsPrisoner)
            {
                return false;
            }
            return pawn.Faction == Faction.OfPlayer;
        }

        internal static bool IsCoreOwnedByPlayer(Building_StorageCore core)
        {
            if (core == null || core.Destroyed || !core.Spawned)
            {
                return false;
            }
            return core.Faction == null || core.Faction == Faction.OfPlayer;
        }

        internal static bool IsInEnabledStorageCore(Thing t, out Building_StorageCore core)
        {
            core = null;
            if (t == null || t.Destroyed || t.Spawned)
            {
                return false;
            }
            Building_StorageCore c = t.ParentHolder as Building_StorageCore;
            if (c != null && IsCoreOwnedByPlayer(c) && c.IsUsableNow && c.HaulSourceEnabled)
            {
                core = c;
                return true;
            }
            return false;
        }

        internal static int GetAvailableStackCount(Thing t)
        {
            if (t == null || t.Destroyed || t.stackCount <= 0)
            {
                return 0;
            }
            int free = CraftIngredientClaims.FreeAmountOf(t);
            return Math.Max(0, Math.Min(t.stackCount, free));
        }

        internal static bool IsCoreItemBusy(Thing t)
        {
            return GetAvailableStackCount(t) <= 0;
        }

        internal static bool IsCoreOrItemForbiddenForPawn(Thing t, Pawn pawn)
        {
            if (t == null)
            {
                return true;
            }
            if (pawn != null && !ForbidUtility.CaresAboutForbidden(pawn, cellTarget: false))
            {
                return false;
            }
            Faction faction = pawn != null ? (pawn.Faction ?? Faction.OfPlayer) : Faction.OfPlayer;
            Faction hostFaction = pawn != null ? pawn.HostFaction : null;
            if (t.IsForbidden(faction) || (hostFaction != null && t.IsForbidden(hostFaction)))
            {
                return true;
            }
            Building_StorageCore core = t.ParentHolder as Building_StorageCore;
            if (core != null
                && (core.IsForbidden(faction) || (hostFaction != null && core.IsForbidden(hostFaction))))
            {
                return true;
            }
            return false;
        }

        internal static bool IsCoreItemReservableForPawn(
            Thing t,
            Pawn pawn,
            int maxPawns = 1,
            int stackCount = -1,
            bool allowForbidden = false,
            bool ignoreReservations = false)
        {
            if (t == null || t.Destroyed || t.stackCount <= 0)
            {
                return false;
            }
            if (GetAvailableStackCount(t) <= 0)
            {
                return false;
            }
            if (pawn == null)
            {
                return allowForbidden || !IsCoreOrItemForbiddenForPawn(t, null);
            }
            if (!allowForbidden && IsCoreOrItemForbiddenForPawn(t, pawn))
            {
                return false;
            }
            if (ignoreReservations)
            {
                return true;
            }
            Map itemMap = t.MapHeld;
            Map pawnMap = pawn.Map ?? pawn.MapHeld;
            if (itemMap != null && pawnMap != null && itemMap == pawnMap)
            {
                return pawn.CanReserve(t, maxPawns, stackCount);
            }
            if (itemMap != null && itemMap.reservationManager != null)
            {
                return !itemMap.reservationManager.IsReservedByAnyoneOf(t, Faction.OfPlayer);
            }
            return true;
        }

        internal static bool IsCoreAccessibleForPawn(Building_StorageCore core, Pawn pawn)
        {
            if (!IsCoreOwnedByPlayer(core) || !core.IsUsableNow || !core.HaulSourceEnabled)
            {
                return false;
            }
            if (IsCoreOrItemForbiddenForPawn(core, pawn))
            {
                return false;
            }
            return true;
        }

        internal static void CollectEnabledCores(Map localMap, bool includeRemote, List<Building_StorageCore> outCores)
        {
            outCores.Clear();
            AppendMapCores(localMap, true, outCores);
            if (!includeRemote)
            {
                return;
            }
            List<Map> maps = Find.Maps;
            if (maps == null)
            {
                return;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                Map m = maps[i];
                if (m != null && m != localMap)
                {
                    AppendMapCores(m, true, outCores);
                }
            }
        }

        internal static void CollectUsableCoresLocalFirst(Map localMap, List<Building_StorageCore> outCores)
        {
            outCores.Clear();
            AppendMapCores(localMap, false, outCores);
            List<Map> maps = Find.Maps;
            if (maps == null)
            {
                return;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                Map m = maps[i];
                if (m != null && m != localMap)
                {
                    AppendMapCores(m, false, outCores);
                }
            }
        }

        internal static void CollectDestinationCoresLocalFirst(Map localMap, IntVec3 anchor, List<Building_StorageCore> outCores)
        {
            outCores.Clear();
            List<Building_StorageCore> remote = null;
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map == null || map.haulDestinationManager == null) continue;
                    List<IHaulSource> sources = map.haulDestinationManager.AllHaulSourcesListForReading;
                    if (sources == null) continue;
                    for (int i = 0; i < sources.Count; i++)
                    {
                        Building_StorageCore core = sources[i] as Building_StorageCore;
                        if (core == null || !IsCoreOwnedByPlayer(core) || !core.IsUsableNow || !core.HaulDestinationEnabled)
                        {
                            continue;
                        }
                        if (map == localMap)
                        {
                            outCores.Add(core);
                        }
                        else
                        {
                            if (remote == null) remote = new List<Building_StorageCore>(4);
                            remote.Add(core);
                        }
                    }
                }
            }

            if (outCores.Count > 1)
            {
                outCores.Sort(delegate (Building_StorageCore a, Building_StorageCore b)
                {
                    StorageSettings sa = a.GetStoreSettings();
                    StorageSettings sb = b.GetStoreSettings();
                    int pa = sa != null ? (int)sa.Priority : (int)StoragePriority.Normal;
                    int pb = sb != null ? (int)sb.Priority : (int)StoragePriority.Normal;
                    int prioCmp = pb.CompareTo(pa);
                    if (prioCmp != 0) return prioCmp;
                    if (anchor.IsValid)
                    {
                        int da = (a.Position - anchor).LengthHorizontalSquared;
                        int db = (b.Position - anchor).LengthHorizontalSquared;
                        return da.CompareTo(db);
                    }
                    return 0;
                });
            }

            if (remote != null)
            {
                if (remote.Count > 1)
                {
                    remote.Sort(delegate (Building_StorageCore a, Building_StorageCore b)
                    {
                        StorageSettings sa = a.GetStoreSettings();
                        StorageSettings sb = b.GetStoreSettings();
                        int pa = sa != null ? (int)sa.Priority : (int)StoragePriority.Normal;
                        int pb = sb != null ? (int)sb.Priority : (int)StoragePriority.Normal;
                        return pb.CompareTo(pa);
                    });
                }
                outCores.AddRange(remote);
            }
        }

        private static void AppendMapCores(Map map, bool requireHaulSourceEnabled, List<Building_StorageCore> outCores)
        {
            if (map == null || map.haulDestinationManager == null)
            {
                return;
            }
            List<IHaulSource> sources = map.haulDestinationManager.AllHaulSourcesListForReading;
            if (sources == null)
            {
                return;
            }
            for (int i = 0; i < sources.Count; i++)
            {
                Building_StorageCore core = sources[i] as Building_StorageCore;
                if (core != null && IsCoreOwnedByPlayer(core) && core.IsUsableNow
                    && (!requireHaulSourceEnabled || core.HaulSourceEnabled))
                {
                    outCores.Add(core);
                }
            }
        }

        [ThreadStatic]
        private static List<Building_StorageCore> tmpCountCores;

        internal static int CountOf(Map localMap, ThingDef def, Pawn pawn, bool includeRemote)
        {
            if (localMap == null || def == null)
            {
                return 0;
            }
            if (tmpCountCores == null)
            {
                tmpCountCores = new List<Building_StorageCore>(8);
            }
            CollectEnabledCores(localMap, includeRemote, tmpCountCores);
            int total = 0;
            for (int i = 0; i < tmpCountCores.Count; i++)
            {
                Building_StorageCore core = tmpCountCores[i];
                if (!IsCoreAccessibleForPawn(core, pawn))
                {
                    continue;
                }
                total += CoreInventoryIndex.CountFreeInCore(core, def, pawn);
            }
            tmpCountCores.Clear();
            return total;
        }

        internal static bool SafeValidate(Predicate<Thing> validator, Thing candidate, out bool threwInvalidPos)
        {
            threwInvalidPos = false;
            if (validator == null)
            {
                return true;
            }
            try
            {
                return validator(candidate);
            }
            catch (IndexOutOfRangeException)
            {
                threwInvalidPos = true;
                return false;
            }
            catch (ArgumentOutOfRangeException)
            {
                threwInvalidPos = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        internal static int ComputeDefaultExtractCount(Pawn pawn, Thing t)
        {
            if (t == null || t.stackCount <= 0)
            {
                return 0;
            }
            if (t.def.stackLimit <= 1)
            {
                return 1;
            }
            int maxCarry = (pawn != null && pawn.carryTracker != null)
                ? pawn.carryTracker.MaxStackSpaceEver(t.def)
                : t.def.stackLimit;
            if (maxCarry <= 0)
            {
                maxCarry = 1;
            }
            return Math.Min(t.stackCount, maxCarry);
        }

        internal static bool TryExtractForPawn(Thing t, int count, Pawn pawn, out Thing extracted)
        {
            extracted = null;
            Building_StorageCore core;
            if (count <= 0 || !IsInEnabledStorageCore(t, out core))
            {
                return false;
            }
            int available = GetAvailableStackCount(t);
            if (available <= 0)
            {
                return false;
            }
            int takeCount = Math.Min(count, available);
            if (takeCount <= 0)
            {
                return false;
            }
            Thing placed;
            if (pawn != null && pawn.Spawned && pawn.Map != null)
            {
                placed = HaulSourceContents.ExtractToFeet(t, takeCount, pawn);
            }
            else
            {
                int taken;
                placed = HaulSourceContents.ExtractTo(t, takeCount, core.InteractionCell, core.Map, out taken);
            }
            if (placed == null || placed.Destroyed || !placed.Spawned)
            {
                return false;
            }
            CompAutoIngest.MarkWithdrawn(placed);
            extracted = placed;
            return true;
        }
    }
}
