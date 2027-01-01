using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DigitalStorage.Components;
using RimWorld;
using Verse;

namespace DigitalStorage.AI
{
    /// <summary>
    /// P1-2 (Thing-based epoll Ready Queues) + P2-1 (per-Map per-WorkGiver 16x16 Spatial Dirty Chunk Bitmap)
    /// for <see cref="CompDigitalWorker"/> scheduling.
    /// </summary>
    internal static class DigitalWorkerEventIndex
    {
        private const int MaxQueueItems = 2048;
        internal const int HotPopLimit = 32;
        internal const int GrowerRefreshTicks = 300;
        internal const int DefaultRefreshTicks = 1800;

        private static readonly object KeyConstruct = new object();
        private static readonly object KeyFilth = new object();
        private static readonly object KeyRepair = new object();

        internal sealed class ThingReadyQueue
        {
            private readonly Queue<Thing> queue = new Queue<Thing>(32);
            private readonly HashSet<Thing> dedup = new HashSet<Thing>();

            public int Count { get { return queue.Count; } }

            public void Enqueue(Thing t)
            {
                if (t != null && !t.Destroyed && t.Spawned && queue.Count < MaxQueueItems && dedup.Add(t))
                {
                    queue.Enqueue(t);
                }
            }

            public bool TryDequeue(out Thing t)
            {
                while (queue.Count > 0)
                {
                    Thing item = queue.Dequeue();
                    dedup.Remove(item);
                    if (item != null && !item.Destroyed && item.Spawned)
                    {
                        t = item;
                        return true;
                    }
                }
                t = null;
                return false;
            }
        }

        /// <summary>
        /// P2-1: 16x16 cell-chunk dirty bitmap (32 bytes for a 250x250 map) isolated per (Map, WorkGiver).
        /// Concurrent events mark both dirtyBits and sweepHitBits so full-sweep commits never lose mid-sweep dirties.
        /// </summary>
        internal sealed class SpatialChunkBitmap
        {
            private readonly int chunksX;
            private readonly int chunksZ;
            private readonly int wordCount;
            private readonly ulong lastWordMask;
            private readonly ulong[] dirtyBits;
            private readonly ulong[] sweepHitBits;

            public int LastFullRefreshTick;
            public CompDigitalWorker SweepOwner;

            public SpatialChunkBitmap(Map map, int now)
            {
                chunksX = Math.Max(1, (map.Size.x + 15) >> 4);
                chunksZ = Math.Max(1, (map.Size.z + 15) >> 4);
                int totalChunks = chunksX * chunksZ;
                wordCount = (totalChunks + 63) >> 6;
                int rem = totalChunks & 63;
                lastWordMask = rem == 0 ? ulong.MaxValue : ((1UL << rem) - 1UL);

                dirtyBits = new ulong[wordCount];
                sweepHitBits = new ulong[wordCount];
                MarkAllDirty(now);
            }

            public void EnsureFresh(int now, int refreshTicks)
            {
                if (now - LastFullRefreshTick >= refreshTicks)
                {
                    MarkAllDirty(now);
                }
            }

            public void MarkAllDirty(int now)
            {
                for (int i = 0; i < wordCount; i++)
                {
                    ulong mask = (i == wordCount - 1) ? lastWordMask : ulong.MaxValue;
                    dirtyBits[i] = mask;
                    if (SweepOwner != null)
                    {
                        sweepHitBits[i] = mask;
                    }
                }
                LastFullRefreshTick = now;
            }

            public bool HasAnyDirtyBits()
            {
                for (int i = 0; i < wordCount; i++)
                {
                    if (dirtyBits[i] != 0UL) return true;
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool IsCellDirty(IntVec3 cell)
            {
                int cx = cell.x >> 4;
                int cz = cell.z >> 4;
                if ((uint)cx >= (uint)chunksX || (uint)cz >= (uint)chunksZ) return true;
                int idx = cz * chunksX + cx;
                return (dirtyBits[idx >> 6] & (1UL << (idx & 63))) != 0UL;
            }

            public void MarkChunksDirty(IntVec3 cell, int radius)
            {
                int cx = cell.x >> 4;
                int cz = cell.z >> 4;
                int minX = Math.Max(0, cx - radius);
                int maxX = Math.Min(chunksX - 1, cx + radius);
                int minZ = Math.Max(0, cz - radius);
                int maxZ = Math.Min(chunksZ - 1, cz + radius);
                bool inSweep = SweepOwner != null;
                for (int z = minZ; z <= maxZ; z++)
                {
                    int row = z * chunksX;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int idx = row + x;
                        int w = idx >> 6;
                        ulong bit = 1UL << (idx & 63);
                        dirtyBits[w] |= bit;
                        if (inSweep) sweepHitBits[w] |= bit;
                    }
                }
            }

            public void BeginFullSweep(CompDigitalWorker owner)
            {
                if (SweepOwner != null && SweepOwner != owner) return;
                SweepOwner = owner;
                Array.Clear(sweepHitBits, 0, wordCount);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void RecordSweepHit(CompDigitalWorker owner, IntVec3 cell)
            {
                if (SweepOwner != owner) return;
                int cx = cell.x >> 4;
                int cz = cell.z >> 4;
                if ((uint)cx >= (uint)chunksX || (uint)cz >= (uint)chunksZ) return;
                int idx = cz * chunksX + cx;
                sweepHitBits[idx >> 6] |= 1UL << (idx & 63);
            }

            public void CommitFullSweep(CompDigitalWorker owner)
            {
                if (SweepOwner != owner) return;
                Array.Copy(sweepHitBits, dirtyBits, wordCount);
                SweepOwner = null;
            }
        }

        private sealed class MapEventState
        {
            public readonly Dictionary<object, ThingReadyQueue> ThingQueues =
                new Dictionary<object, ThingReadyQueue>();
            public readonly Dictionary<WorkGiver, SpatialChunkBitmap> ChunkBitmaps =
                new Dictionary<WorkGiver, SpatialChunkBitmap>();

            public void EnqueueThing(object key, Thing thing)
            {
                ThingReadyQueue q;
                if (!ThingQueues.TryGetValue(key, out q))
                {
                    q = new ThingReadyQueue();
                    ThingQueues[key] = q;
                }
                q.Enqueue(thing);
            }
        }

        private static readonly Dictionary<Map, MapEventState> States = new Dictionary<Map, MapEventState>();

        private static MapEventState GetOrCreate(Map map)
        {
            if (map == null) return null;
            MapEventState st;
            if (!States.TryGetValue(map, out st))
            {
                st = new MapEventState();
                States[map] = st;
            }
            return st;
        }

        internal static void ClearAll()
        {
            States.Clear();
        }

        internal static SpatialChunkBitmap GetChunkBitmap(Map map, WorkGiver giver, int now)
        {
            MapEventState st = GetOrCreate(map);
            if (st == null || giver == null) return null;
            SpatialChunkBitmap bmp;
            if (!st.ChunkBitmaps.TryGetValue(giver, out bmp))
            {
                bmp = new SpatialChunkBitmap(map, now);
                st.ChunkBitmaps[giver] = bmp;
            }
            return bmp;
        }

        internal static ThingReadyQueue GetThingQueue(Map map, WorkGiver_Scanner scanner, DigitalTaskAdapter adapter)
        {
            MapEventState st;
            if (map == null || !States.TryGetValue(map, out st)) return null;
            object key = ResolveThingQueueKey(scanner, adapter);
            ThingReadyQueue q;
            return (key != null && st.ThingQueues.TryGetValue(key, out q)) ? q : null;
        }

        private static object ResolveThingQueueKey(WorkGiver_Scanner scanner, DigitalTaskAdapter adapter)
        {
            if (adapter is DigitalTaskAdapter_Construct) return KeyConstruct;
            if (scanner is WorkGiver_CleanFilth) return KeyFilth;
            if (scanner is WorkGiver_Repair || scanner is WorkGiver_FixBrokenDownBuilding) return KeyRepair;
            if (scanner is WorkGiver_Deconstruct) return DesignationDefOf.Deconstruct;
            if (scanner is WorkGiver_PaintBuilding) return DesignationDefOf.PaintBuilding;
            if (scanner is WorkGiver_RemovePaintBuilding) return DesignationDefOf.RemovePaintBuilding;
            if (scanner is WorkGiver_Open) return DesignationDefOf.Open;
            if (scanner is WorkGiver_RemoveBuilding && VanillaConstructReflect.P_WorkGiver_RemoveBuilding_Designation != null)
            {
                return VanillaConstructReflect.P_WorkGiver_RemoveBuilding_Designation.GetValue(scanner, null) as DesignationDef;
            }
            return null;
        }

        internal static void PushConstructThing(Map map, Thing thing) { PushThing(map, KeyConstruct, thing); }
        internal static void PushFilth(Map map, Thing filth) { PushThing(map, KeyFilth, filth); }
        internal static void PushRepairThing(Map map, Thing building) { PushThing(map, KeyRepair, building); }

        private static void PushThing(Map map, object key, Thing thing)
        {
            if (map != null && thing != null && Scribe.mode == LoadSaveMode.Inactive)
            {
                GetOrCreate(map).EnqueueThing(key, thing);
            }
        }

        internal static void PushDesignation(Map map, Designation des)
        {
            if (map == null || des == null || des.def == null || Scribe.mode != LoadSaveMode.Inactive) return;
            if (des.target.HasThing && des.target.Thing != null)
            {
                GetOrCreate(map).EnqueueThing(des.def, des.target.Thing);
                MarkCellDirty(map, des.target.Thing.Position, 0);
            }
            else if (des.target.Cell.IsValid)
            {
                MarkCellDirty(map, des.target.Cell, 0);
            }
        }

        internal static void MarkCellDirty(Map map, IntVec3 cell, int radius)
        {
            MapEventState st;
            if (map == null || !cell.IsValid || !States.TryGetValue(map, out st) || st.ChunkBitmaps.Count == 0)
            {
                return;
            }
            foreach (SpatialChunkBitmap bmp in st.ChunkBitmaps.Values)
            {
                bmp.MarkChunksDirty(cell, radius);
            }
        }

        internal static void NotifyMaterialArrived(Map map, ThingDef def)
        {
            if (def == null) return;
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            bool isDye = def == ThingDefOf.Dye;
            List<Map> maps = Find.Maps;
            if (maps != null && maps.Count > 0)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null) continue;
                    DigitalWorkerScheduler.WakeMap(m);
                    MapEventState st;
                    if (isDye && States.TryGetValue(m, out st))
                    {
                        foreach (KeyValuePair<WorkGiver, SpatialChunkBitmap> kv in st.ChunkBitmaps)
                        {
                            if (kv.Key is WorkGiver_PaintFloor) kv.Value.MarkAllDirty(now);
                        }
                    }
                }
            }
            else if (map != null)
            {
                DigitalWorkerScheduler.WakeMap(map);
            }
        }
    }

    /// <summary>
    /// P2-2: CSMA/CA NAV-style unified cross-proxy material lease shared between
    /// Construction/Transcendent proxies and Crafting Proxies.
    /// </summary>
    internal static class CrossProxyMaterialLease
    {
        private struct DefAmount
        {
            public ThingDef Def;
            public int Count;
        }

        private sealed class LeaseRecord
        {
            public Map Map;
            public readonly List<DefAmount> Entries = new List<DefAmount>(4);
        }

        private static readonly Dictionary<Map, Dictionary<ThingDef, int>> TotalsByMap =
            new Dictionary<Map, Dictionary<ThingDef, int>>();
        private static readonly Dictionary<object, LeaseRecord> LeasesByOwner =
            new Dictionary<object, LeaseRecord>();

        internal static void ClearAll()
        {
            TotalsByMap.Clear();
            LeasesByOwner.Clear();
        }

        internal static void AcquireForConstruct(DigitalTask_Construct construct, Map map)
        {
            if (construct == null || map == null || construct.target == null || construct.target.Destroyed) return;
            Blueprint bp = construct.target as Blueprint;
            if (bp != null)
            {
                List<ThingDefCountClass> costList = bp.TotalMaterialCost();
                if (costList == null) return;
                for (int i = 0; i < costList.Count; i++)
                {
                    ThingDefCountClass c = costList[i];
                    if (c != null && c.thingDef != null && c.count > 0) Acquire(construct, map, c.thingDef, c.count);
                }
                return;
            }
            Frame frame = construct.target as Frame;
            if (frame != null && !frame.IsCompleted())
            {
                List<ThingDefCountClass> costList = frame.TotalMaterialCost();
                if (costList == null) return;
                for (int i = 0; i < costList.Count; i++)
                {
                    ThingDefCountClass c = costList[i];
                    if (c != null && c.thingDef != null && c.count > 0)
                    {
                        int missing = frame.ThingCountNeeded(c.thingDef);
                        if (missing > 0) Acquire(construct, map, c.thingDef, missing);
                    }
                }
            }
        }

        internal static void Acquire(object owner, Map map, ThingDef def, int count)
        {
            if (owner == null || map == null || def == null || count <= 0) return;
            LeaseRecord rec;
            if (!LeasesByOwner.TryGetValue(owner, out rec))
            {
                rec = new LeaseRecord { Map = map };
                LeasesByOwner[owner] = rec;
            }
            else if (rec.Map != map)
            {
                Release(owner, true);
                rec = new LeaseRecord { Map = map };
                LeasesByOwner[owner] = rec;
            }

            bool merged = false;
            for (int i = 0; i < rec.Entries.Count; i++)
            {
                if (rec.Entries[i].Def == def)
                {
                    DefAmount cur = rec.Entries[i];
                    cur.Count += count;
                    rec.Entries[i] = cur;
                    merged = true;
                    break;
                }
            }
            if (!merged) rec.Entries.Add(new DefAmount { Def = def, Count = count });

            Dictionary<ThingDef, int> perDef;
            if (!TotalsByMap.TryGetValue(map, out perDef))
            {
                perDef = new Dictionary<ThingDef, int>(16);
                TotalsByMap[map] = perDef;
            }
            int total;
            perDef.TryGetValue(def, out total);
            perDef[def] = total + count;
        }

        internal static void Release(object owner, bool notifyWaiters)
        {
            LeaseRecord rec;
            if (owner == null || !LeasesByOwner.TryGetValue(owner, out rec)) return;
            LeasesByOwner.Remove(owner);
            Map map = rec.Map;
            if (map == null || rec.Entries.Count == 0) return;

            Dictionary<ThingDef, int> perDef;
            TotalsByMap.TryGetValue(map, out perDef);
            for (int i = 0; i < rec.Entries.Count; i++)
            {
                DefAmount entry = rec.Entries[i];
                if (entry.Def == null || entry.Count <= 0) continue;
                int cur;
                if (perDef != null && perDef.TryGetValue(entry.Def, out cur))
                {
                    int next = cur - entry.Count;
                    if (next <= 0) perDef.Remove(entry.Def);
                    else perDef[entry.Def] = next;
                }
                if (notifyWaiters)
                {
                    CraftPVScheduler.NotifyCoreItemAdded(map, entry.Def);
                    DigitalWorkerEventIndex.NotifyMaterialArrived(map, entry.Def);
                }
            }
            if (perDef != null && perDef.Count == 0) TotalsByMap.Remove(map);
        }

        internal static int ReservedCount(Map map, ThingDef def)
        {
            Dictionary<ThingDef, int> perDef;
            int total;
            return (map != null && def != null
                && TotalsByMap.TryGetValue(map, out perDef)
                && perDef.TryGetValue(def, out total))
                ? total
                : 0;
        }

        internal static int OwnedBy(object owner, Map map, ThingDef def)
        {
            LeaseRecord rec;
            if (owner == null || map == null || def == null
                || !LeasesByOwner.TryGetValue(owner, out rec)
                || rec.Map != map)
            {
                return 0;
            }
            for (int i = 0; i < rec.Entries.Count; i++)
            {
                if (rec.Entries[i].Def == def) return rec.Entries[i].Count;
            }
            return 0;
        }
    }
}
