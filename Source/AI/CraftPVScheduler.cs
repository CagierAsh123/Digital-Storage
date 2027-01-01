using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DigitalStorage.Components;
using RimWorld;
using UnityEngine;
using Verse;

namespace DigitalStorage.AI
{
    /// <summary>
    /// OS-style P/V concurrency kernel for Digital Storage Crafting Proxies:
    /// 1. Binary Semaphore (BenchMutex) per workbench with owner + active-work liveness verification.
    ///    Eliminates Hold-and-Wait deadlocks: a bench is ONLY held while a craft is actively running (HasWork == true).
    /// 2. Atomic multi-resource TryP(bench, ingredients): if ingredient acquisition fails, immediately V(bench) + V(ingredients)
    ///    so waiting peers can claim the bench on the EXACT same tick (0-tick delay).
    /// 3. Condition-variable WakeupBus on V(): releasing a bench or producing an item immediately wakes plans waiting on that
    ///    bench or ingredient without waiting for backoff timers.
    /// 4. Fair priority ordering: CraftJob dependency depth descending -> finite orders ahead of Forever -> round-robin among
    ///    Forever orders sharing a bench, while preserving user ordering among finite orders.
    /// </summary>
    internal static class CraftPVScheduler
    {
        private const int MaterialBackoffBaseTicks = 60;
        private const int MaterialBackoffMaxTicks = 960;
        private const int TransientBackoffTicks = 30;
        private const int TransientBackoffMaxTicks = 240;
        private const int NoBenchBackoffTicks = 60;
        private const int NoBenchBackoffMaxTicks = 480;

        internal sealed class BenchLease
        {
            public CompBillAutomation Owner;
            public CraftLine HolderLine;
            public bool InProbe;
        }

        internal sealed class PlanState
        {
            public string LastBlockKey;
            public int NextProbeTick;
            public int FailStreak;
            public long LastRunSeq;

            public void ClearBlock()
            {
                LastBlockKey = null;
                NextProbeTick = 0;
                FailStreak = 0;
            }

            public void SetBlock(string blockKey, int nextProbeTick)
            {
                LastBlockKey = blockKey;
                NextProbeTick = nextProbeTick;
            }

            public void SetBlockBEB(string blockKey, int now, int baseTicks, int maxTicks, int jitterSeed)
            {
                int shift = FailStreak < 0 ? 0 : (FailStreak > 4 ? 4 : FailStreak);
                int delay = Math.Min(maxTicks, baseTicks << shift);
                int jitter = ((jitterSeed ^ (FailStreak * 31)) & 0x7FFFFFFF) % 19;
                FailStreak = Math.Min(FailStreak + 1, 6);
                LastBlockKey = blockKey;
                NextProbeTick = now + delay + jitter;
            }

            public void Wake()
            {
                NextProbeTick = 0;
                FailStreak = 0;
            }
        }

        private sealed class ScannedBenchCache
        {
            public readonly HashSet<Thing> Set = new HashSet<Thing>();
            public int LastCount = -1;
            public bool Dirty = true;
        }

        private static readonly Dictionary<Map, Dictionary<Thing, BenchLease>> BenchLocks =
            new Dictionary<Map, Dictionary<Thing, BenchLease>>();
        private static readonly Dictionary<Map, HashSet<CompBillAutomation>> ProxiesByMap =
            new Dictionary<Map, HashSet<CompBillAutomation>>();
        private static readonly ConditionalWeakTable<CraftPlan, PlanState> PlanStates =
            new ConditionalWeakTable<CraftPlan, PlanState>();
        private static readonly ConditionalWeakTable<CompBillAutomation, ScannedBenchCache> ScannedSets =
            new ConditionalWeakTable<CompBillAutomation, ScannedBenchCache>();
        private static readonly List<Thing> TmpBenchKeys = new List<Thing>();
        private static readonly List<CompBillAutomation> TmpDeadProxies = new List<CompBillAutomation>();
        private static readonly Dictionary<RecipeDef, int> TmpDepthMap = new Dictionary<RecipeDef, int>(32);
        private static readonly Dictionary<CraftPlan, int> TmpUserIndex = new Dictionary<CraftPlan, int>(32);
        private static readonly List<CraftPlan> TmpOrdered = new List<CraftPlan>(32);
        private static readonly List<Thing> TmpCandidateBenches = new List<Thing>(8);
        private static long globalRunSeq;

        internal static void RegisterProxy(CompBillAutomation comp)
        {
            Map map = (comp != null && comp.parent != null) ? comp.parent.Map : null;
            if (map == null)
            {
                return;
            }
            HashSet<CompBillAutomation> set;
            if (!ProxiesByMap.TryGetValue(map, out set))
            {
                set = new HashSet<CompBillAutomation>();
                ProxiesByMap[map] = set;
            }
            set.Add(comp);
        }

        internal static void UnregisterProxy(CompBillAutomation comp, Map map)
        {
            if (comp == null)
            {
                return;
            }
            Map m = map ?? ((comp.parent != null) ? comp.parent.MapHeld : null);
            HashSet<CompBillAutomation> set;
            if (m != null && ProxiesByMap.TryGetValue(m, out set))
            {
                set.Remove(comp);
                if (set.Count == 0)
                {
                    ProxiesByMap.Remove(m);
                }
            }
            InvalidateScannedSet(comp);
        }

        internal static void InvalidateScannedSet(CompBillAutomation comp)
        {
            ScannedBenchCache cache;
            if (comp != null && ScannedSets.TryGetValue(comp, out cache))
            {
                cache.Dirty = true;
            }
        }

        private static HashSet<Thing> GetScannedSet(CompBillAutomation comp)
        {
            List<Thing> benches = comp.BenchesInternal;
            if (benches == null)
            {
                return null;
            }
            ScannedBenchCache cache = ScannedSets.GetOrCreateValue(comp);
            if (cache.Dirty || cache.LastCount != benches.Count)
            {
                cache.Set.Clear();
                for (int i = 0; i < benches.Count; i++)
                {
                    if (benches[i] != null)
                    {
                        cache.Set.Add(benches[i]);
                    }
                }
                cache.LastCount = benches.Count;
                cache.Dirty = false;
            }
            return cache.Set;
        }

        // -------------------------------------------------------------------------
        // 1. Binary Semaphore (BenchMutex): P / V with liveness reaping
        // -------------------------------------------------------------------------

        private static bool IsLeaseAlive(Thing bench, BenchLease lease)
        {
            if (lease == null || lease.Owner == null)
            {
                return false;
            }
            if (bench == null || bench.Destroyed || !bench.Spawned)
            {
                return false;
            }
            Thing ownerParent = lease.Owner.parent;
            if (ownerParent == null || ownerParent.Destroyed || !ownerParent.Spawned || !lease.Owner.CanWork)
            {
                return false;
            }
            if (lease.InProbe)
            {
                return true;
            }
            if (lease.HolderLine == null)
            {
                // Legacy caller without a CraftLine handle: trust owner liveness.
                return true;
            }
            if (!lease.HolderLine.HasWork)
            {
                return false;
            }
            return ReferenceEquals(lease.HolderLine.Bench, bench);
        }

        public static CompBillAutomation BenchOwnerOf(Map map, Thing bench)
        {
            if (map == null || bench == null)
            {
                return null;
            }
            Dictionary<Thing, BenchLease> mapLocks;
            if (!BenchLocks.TryGetValue(map, out mapLocks))
            {
                return null;
            }
            BenchLease lease;
            if (!mapLocks.TryGetValue(bench, out lease))
            {
                return null;
            }
            if (!IsLeaseAlive(bench, lease))
            {
                mapLocks.Remove(bench);
                if (mapLocks.Count == 0)
                {
                    BenchLocks.Remove(map);
                }
                return null;
            }
            return lease.Owner;
        }

        public static bool IsBenchFree(Map map, Thing bench)
        {
            return BenchOwnerOf(map, bench) == null;
        }

        public static bool TryPBench(Map map, Thing bench, CompBillAutomation owner, CraftLine line, bool inProbe)
        {
            if (map == null || bench == null || owner == null)
            {
                return false;
            }
            if (bench.Destroyed || !bench.Spawned)
            {
                return false;
            }

            Dictionary<Thing, BenchLease> mapLocks;
            if (!BenchLocks.TryGetValue(map, out mapLocks))
            {
                mapLocks = new Dictionary<Thing, BenchLease>();
                BenchLocks[map] = mapLocks;
            }

            BenchLease existing;
            if (mapLocks.TryGetValue(bench, out existing))
            {
                if (IsLeaseAlive(bench, existing))
                {
                    // Allow re-entrant commit by the exact same owner+line; reject everyone else (including another line on same proxy!).
                    if (existing.Owner == owner && ReferenceEquals(existing.HolderLine, line))
                    {
                        existing.InProbe = inProbe;
                        return true;
                    }
                    return false;
                }
                mapLocks.Remove(bench);
            }

            mapLocks[bench] = new BenchLease
            {
                Owner = owner,
                HolderLine = line,
                InProbe = inProbe
            };
            return true;
        }

        public static void CommitBench(Map map, Thing bench, CompBillAutomation owner, CraftLine line)
        {
            if (map == null || bench == null || owner == null)
            {
                return;
            }
            Dictionary<Thing, BenchLease> mapLocks;
            BenchLease lease;
            if (BenchLocks.TryGetValue(map, out mapLocks) &&
                mapLocks.TryGetValue(bench, out lease) &&
                lease.Owner == owner &&
                ReferenceEquals(lease.HolderLine, line))
            {
                lease.InProbe = false;
            }
        }

        public static void VBench(Map map, Thing bench, CompBillAutomation owner, CraftLine line, bool broadcastWakeup, RecipeDef completedRecipe = null)
        {
            if (map == null || bench == null)
            {
                return;
            }
            bool released = false;
            Dictionary<Thing, BenchLease> mapLocks;
            BenchLease lease;
            if (BenchLocks.TryGetValue(map, out mapLocks) &&
                mapLocks.TryGetValue(bench, out lease))
            {
                bool ownerMatches = owner == null || lease.Owner == owner;
                bool lineMatches = line == null || ReferenceEquals(lease.HolderLine, line);
                if ((ownerMatches && lineMatches) || !IsLeaseAlive(bench, lease))
                {
                    mapLocks.Remove(bench);
                    released = true;
                    if (mapLocks.Count == 0)
                    {
                        BenchLocks.Remove(map);
                    }
                }
            }
            if (released && broadcastWakeup)
            {
                SignalBenchAndProducts(map, bench, completedRecipe);
            }
        }

        public static void ReleaseAllBenches(Map map, CompBillAutomation owner)
        {
            if (map == null || owner == null)
            {
                return;
            }
            Dictionary<Thing, BenchLease> mapLocks;
            if (!BenchLocks.TryGetValue(map, out mapLocks))
            {
                return;
            }
            TmpBenchKeys.Clear();
            foreach (KeyValuePair<Thing, BenchLease> kv in mapLocks)
            {
                if (kv.Value == null || kv.Value.Owner == owner || !IsLeaseAlive(kv.Key, kv.Value))
                {
                    TmpBenchKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < TmpBenchKeys.Count; i++)
            {
                mapLocks.Remove(TmpBenchKeys[i]);
            }
            if (mapLocks.Count == 0)
            {
                BenchLocks.Remove(map);
            }
            for (int i = 0; i < TmpBenchKeys.Count; i++)
            {
                SignalBenchAndProducts(map, TmpBenchKeys[i], null);
            }
            TmpBenchKeys.Clear();
        }

        public static void ClearAll()
        {
            BenchLocks.Clear();
            ProxiesByMap.Clear();
            TmpBenchKeys.Clear();
            TmpDeadProxies.Clear();
        }

        // -------------------------------------------------------------------------
        // 2. Plan Runtime State & Condition-Variable Wakeup Bus
        // -------------------------------------------------------------------------

        public static PlanState StateOf(CraftPlan plan)
        {
            return plan != null ? PlanStates.GetOrCreateValue(plan) : null;
        }

        public static string GetBlockKey(CraftPlan plan)
        {
            if (plan == null)
            {
                return null;
            }
            PlanState st;
            return PlanStates.TryGetValue(plan, out st) ? st.LastBlockKey : null;
        }

        public static void ClearPlanBlock(CraftPlan plan)
        {
            PlanState st;
            if (plan != null && PlanStates.TryGetValue(plan, out st))
            {
                st.ClearBlock();
            }
        }

        public static void SignalBenchAndProducts(Map map, Thing freedBench, RecipeDef completedRecipe)
        {
            HashSet<CompBillAutomation> proxies;
            if (map == null || !ProxiesByMap.TryGetValue(map, out proxies) || proxies.Count == 0)
            {
                return;
            }

            List<ThingDefCountClass> products = (completedRecipe != null) ? completedRecipe.products : null;
            bool hasProducts = products != null && products.Count > 0;
            TmpDeadProxies.Clear();

            foreach (CompBillAutomation proxy in proxies)
            {
                Thing parent = (proxy != null) ? proxy.parent : null;
                if (parent == null || parent.Destroyed || !parent.Spawned || parent.Map != map)
                {
                    TmpDeadProxies.Add(proxy);
                    continue;
                }
                List<CraftPlan> plans = proxy.PlansInternal;
                if (plans == null)
                {
                    continue;
                }
                for (int j = 0; j < plans.Count; j++)
                {
                    CraftPlan plan = plans[j];
                    PlanState st;
                    if (plan == null || !PlanStates.TryGetValue(plan, out st))
                    {
                        continue;
                    }
                    if (st.NextProbeTick <= 0)
                    {
                        continue;
                    }
                    RecipeDef r = plan.recipe;
                    if (r == null)
                    {
                        continue;
                    }
                    if (freedBench != null && CompBillAutomation.CanCraft(freedBench, r))
                    {
                        st.Wake();
                        continue;
                    }
                    if (hasProducts && RecipeUsesAnyProduct(r, products))
                    {
                        st.Wake();
                    }
                }
            }

            for (int i = 0; i < TmpDeadProxies.Count; i++)
            {
                proxies.Remove(TmpDeadProxies[i]);
            }
            TmpDeadProxies.Clear();
        }

        public static void NotifyCoreItemAdded(Map map, ThingDef addedDef)
        {
            if (addedDef == null || ProxiesByMap.Count == 0)
            {
                return;
            }
            int now = (Find.TickManager != null) ? Find.TickManager.TicksGame : 0;
            foreach (KeyValuePair<Map, HashSet<CompBillAutomation>> kv in ProxiesByMap)
            {
                Map proxyMap = kv.Key;
                HashSet<CompBillAutomation> proxies = kv.Value;
                if (proxyMap == null || proxies == null || proxies.Count == 0)
                {
                    continue;
                }
                foreach (CompBillAutomation proxy in proxies)
                {
                    Thing parent = (proxy != null) ? proxy.parent : null;
                    if (parent == null || parent.Destroyed || !parent.Spawned || parent.Map != proxyMap)
                    {
                        continue;
                    }
                    List<CraftPlan> plans = proxy.PlansInternal;
                    if (plans == null)
                    {
                        continue;
                    }
                    for (int i = 0; i < plans.Count; i++)
                    {
                        CraftPlan plan = plans[i];
                        PlanState st;
                        if (plan == null || !PlanStates.TryGetValue(plan, out st) || st.NextProbeTick <= now)
                        {
                            continue;
                        }
                        if (plan.recipe != null && RecipeAcceptsDef(plan.recipe, addedDef))
                        {
                            st.Wake();
                        }
                    }
                }
            }
        }

        private static bool RecipeAcceptsDef(RecipeDef recipe, ThingDef def)
        {
            List<IngredientCount> ings = (recipe != null) ? recipe.ingredients : null;
            if (ings == null || ings.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < ings.Count; i++)
            {
                IngredientCount ing = ings[i];
                if (ing == null)
                {
                    continue;
                }
                if (ing.IsFixedIngredient)
                {
                    if (ing.FixedIngredient == def)
                    {
                        return true;
                    }
                }
                else if (ing.filter != null && ing.filter.Allows(def))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool RecipeUsesAnyProduct(RecipeDef recipe, List<ThingDefCountClass> products)
        {
            List<IngredientCount> ings = (recipe != null) ? recipe.ingredients : null;
            if (ings == null || ings.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < products.Count; i++)
            {
                ThingDef prodDef = (products[i] != null) ? products[i].thingDef : null;
                if (prodDef == null)
                {
                    continue;
                }
                for (int j = 0; j < ings.Count; j++)
                {
                    IngredientCount ing = ings[j];
                    if (ing != null && ing.filter != null && ing.filter.Allows(prodDef))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // -------------------------------------------------------------------------
        // 3. Fair Priority Ordering
        // -------------------------------------------------------------------------

        internal static List<CraftPlan> OrderCandidates(CompBillAutomation comp)
        {
            List<CraftPlan> plans = comp.PlansInternal;
            TmpOrdered.Clear();
            if (plans == null || plans.Count == 0)
            {
                return TmpOrdered;
            }

            TmpDepthMap.Clear();
            List<CraftJob> jobs = comp.JobsInternal;
            if (jobs != null)
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    CraftJob job = jobs[i];
                    if (job == null || !job.Active)
                    {
                        continue;
                    }
                    List<CraftJobStep> steps = job.steps;
                    if (steps == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < steps.Count; j++)
                    {
                        CraftJobStep step = steps[j];
                        if (step == null || step.recipe == null)
                        {
                            continue;
                        }
                        int cur;
                        if (!TmpDepthMap.TryGetValue(step.recipe, out cur) || step.depth > cur)
                        {
                            TmpDepthMap[step.recipe] = step.depth;
                        }
                    }
                }
            }

            TmpUserIndex.Clear();
            for (int i = 0; i < plans.Count; i++)
            {
                CraftPlan p = plans[i];
                if (p != null)
                {
                    TmpOrdered.Add(p);
                    TmpUserIndex[p] = i;
                }
            }

            TmpOrdered.Sort(CompareCandidates);
            return TmpOrdered;
        }

        private static int CompareCandidates(CraftPlan a, CraftPlan b)
        {
            int va;
            int vb;
            int da = (a.recipe != null && TmpDepthMap.TryGetValue(a.recipe, out va)) ? va : 0;
            int db = (b.recipe != null && TmpDepthMap.TryGetValue(b.recipe, out vb)) ? vb : 0;
            if (da != db)
            {
                return db.CompareTo(da);
            }

            bool fa = a.mode != CraftPlan.ModeForever;
            bool fb = b.mode != CraftPlan.ModeForever;
            if (fa != fb)
            {
                return fa ? -1 : 1;
            }

            if (!fa && !fb)
            {
                long sa = StateOf(a).LastRunSeq;
                long sb = StateOf(b).LastRunSeq;
                if (sa != sb)
                {
                    return sa.CompareTo(sb);
                }
            }

            return TmpUserIndex[a].CompareTo(TmpUserIndex[b]);
        }

        // -------------------------------------------------------------------------
        // 4. SyncLines (Pruning & State Refresh ONLY - No Idle Bench Holding!)
        // -------------------------------------------------------------------------

        internal static void RunSyncLines(CompBillAutomation comp, Map map)
        {
            if (comp == null || map == null)
            {
                return;
            }

            RegisterProxy(comp);
            int ticksGame = Find.TickManager.TicksGame;
            comp.RefreshJobStates(map, ticksGame);
            comp.RefreshUpstreamGating();

            List<CraftPlan> plans = comp.PlansInternal;
            if (plans == null)
            {
                return;
            }

            int parallelCap = Mathf.Max(1, comp.ParallelPerStep);
            HashSet<Thing> scannedSet = GetScannedSet(comp);
            HashSet<Thing> usedBenches = comp.UsedBenchesInternal;

            for (int i = plans.Count - 1; i >= 0; i--)
            {
                CraftPlan plan = plans[i];
                if (plan == null)
                {
                    continue;
                }
                comp.RefreshTargetStateIfStale(plan, map);

                List<CraftLine> lines = plan.lines;
                if (lines == null || lines.Count == 0)
                {
                    if (!plan.Maintained || !plan.CanStartNewWork)
                    {
                        ClearPlanBlock(plan);
                    }
                    continue;
                }

                RecipeDef recipe = plan.recipe;
                for (int j = lines.Count - 1; j >= 0; j--)
                {
                    CraftLine line = lines[j];
                    if (line == null)
                    {
                        lines.RemoveAt(j);
                        continue;
                    }
                    Thing bench = line.Bench;
                    bool hasWork = line.HasWork;
                    bool outOfRange = scannedSet != null && bench != null && !scannedSet.Contains(bench);

                    // Strictly enforce no idle bench-holding: any line without active work is immediately released.
                    if (!hasWork ||
                        !plan.Maintained ||
                        bench == null || bench.Destroyed || !bench.Spawned ||
                        outOfRange || !CompBillAutomation.BenchUsable(bench) || !CompBillAutomation.CanCraft(bench, recipe))
                    {
                        ReleaseLinePV(comp, map, lines, j, true, null);
                    }
                }

                while (lines.Count > parallelCap)
                {
                    ReleaseLinePV(comp, map, lines, lines.Count - 1, true, null);
                }
            }

            // Rebuild usedBenches strictly from live working lines.
            usedBenches.Clear();
            for (int i = 0; i < plans.Count; i++)
            {
                CraftPlan plan = plans[i];
                if (plan == null || plan.lines == null)
                {
                    continue;
                }
                for (int j = 0; j < plan.lines.Count; j++)
                {
                    CraftLine line = plan.lines[j];
                    if (line != null && line.HasWork && line.Bench != null)
                    {
                        usedBenches.Add(line.Bench);
                    }
                }
            }
        }

        // -------------------------------------------------------------------------
        // 5. AdvanceAll (Immediate V(bench) + V(ingredients) + Signal on Finish/Abort)
        // -------------------------------------------------------------------------

        internal static void RunAdvanceAll(CompBillAutomation comp, Pawn w, Map map, int now)
        {
            List<CraftPlan> plans = comp.PlansInternal;
            if (plans == null || plans.Count == 0 || map == null || w == null)
            {
                return;
            }

            RegisterProxy(comp);
            float speedMult = Math.Max(0.01f, comp.Props.workSpeedMult) * comp.OverclockSpeedMult;
            HashSet<Thing> scannedSet = GetScannedSet(comp);
            bool anyCompleted = false;

            // Fast check: skip entering DigitalWorkerScope completely if no active crafting lines exist.
            bool anyLines = false;
            for (int i = 0; i < plans.Count; i++)
            {
                if (plans[i] != null && plans[i].lines != null && plans[i].lines.Count > 0)
                {
                    anyLines = true;
                    break;
                }
            }
            if (!anyLines)
            {
                return;
            }

            DigitalWorkerScope.Enter(w, map, comp.parent.PositionHeld);
            try
            {
                for (int i = 0; i < plans.Count; i++)
                {
                    CraftPlan plan = plans[i];
                    if (plan == null)
                    {
                        continue;
                    }
                    List<CraftLine> lines = plan.lines;
                    if (lines == null || lines.Count == 0)
                    {
                        continue;
                    }

                    for (int j = lines.Count - 1; j >= 0; j--)
                    {
                        CraftLine line = lines[j];
                        if (line == null || !line.HasWork)
                        {
                            ReleaseLinePV(comp, map, lines, j, true, null);
                            continue;
                        }

                        Thing bench = line.Bench;
                        bool outOfRange = scannedSet != null && bench != null && !scannedSet.Contains(bench);
                        bool stillValid = !outOfRange && CompBillAutomation.StillValid(plan, line, map);
                        if (!stillValid)
                        {
                            ReleaseLinePV(comp, map, lines, j, true, null);
                            StateOf(plan).Wake();
                            continue;
                        }

                        line.WorkLeft -= Math.Max(0f, line.BaseRate) * speedMult;

                        try
                        {
                            if (line.Bill != null)
                            {
                                line.Bill.Notify_PawnDidWork(w);
                            }
                        }
                        catch (Exception)
                        {
                        }

                        if (line.WorkLeft > 0f)
                        {
                            continue;
                        }

                        CraftResult result;
                        try
                        {
                            result = BillCraftFunnel.TryComplete(comp, plan, line, map, w);
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorOnce("[DigitalStorage] 制作代理结算异常（释放工作台与原料认领）：" + ex, 88224401);
                            ReleaseLinePV(comp, map, lines, j, true, null);
                            StateOf(plan).SetBlock("DS_BA_NoBill", now + 300);
                            continue;
                        }

                        if (result == CraftResult.NoBudget)
                        {
                            line.WorkLeft = 0f;
                            continue;
                        }

                        RecipeDef completedRecipe = (result == CraftResult.Done) ? plan.recipe : null;

                        // Immediate V(ingredients) + V(bench) + Condition Signal!
                        ReleaseLinePV(comp, map, lines, j, true, completedRecipe);

                        if (result == CraftResult.Done)
                        {
                            anyCompleted = true;
                            StateOf(plan).ClearBlock();
                            if (plan.Done)
                            {
                                comp.NotifyPlanDone(plan);
                                break;
                            }
                        }
                        else
                        {
                            StateOf(plan).SetBlock("DS_BA_NoBill", now + TransientBackoffTicks);
                        }
                    }
                }
            }
            finally
            {
                DigitalWorkerScope.Exit(w);
            }

            if (anyCompleted)
            {
                comp.RefreshJobStates(map, now);
                comp.RefreshUpstreamGating();
            }
        }

        // -------------------------------------------------------------------------
        // 6. ProbeAll (Atomic TryP(bench, ingredients) Dispatcher - 0 Hold-and-Wait!)
        // -------------------------------------------------------------------------

        internal static void RunProbeAll(CompBillAutomation comp, Map map, Pawn w, int now)
        {
            if (comp == null || map == null || w == null)
            {
                return;
            }

            List<CraftPlan> plans = comp.PlansInternal;
            if (plans == null || plans.Count == 0)
            {
                return;
            }

            int maxSlots = Math.Max(1, comp.Props.maxSlots);
            int freeSlots = maxSlots - comp.TotalLines();
            if (freeSlots <= 0)
            {
                return;
            }

            int parallelCap = Mathf.Max(1, comp.ParallelPerStep);

            // Zero-allocation fast early-exit when no plan is eligible to probe on this tick.
            bool anyReady = false;
            for (int i = 0; i < plans.Count; i++)
            {
                CraftPlan p = plans[i];
                if (p == null || !p.Maintained)
                {
                    continue;
                }
                PlanState st;
                if (PlanStates.TryGetValue(p, out st) && now < st.NextProbeTick)
                {
                    continue;
                }
                if (p.lines != null && p.lines.Count >= parallelCap)
                {
                    continue;
                }
                // Skip satisfied Maintain-mode plans until their 30-tick recount window expires.
                if (p.mode == CraftPlan.ModeTarget && !p.CanStartNewWork)
                {
                    if (p.countedTick > 0 && now - p.countedTick < 30)
                    {
                        continue;
                    }
                }
                anyReady = true;
                break;
            }
            if (!anyReady)
            {
                return;
            }

            int budget = Math.Max(1, comp.Props.maxProbesPerTick);
            List<Thing> benches = comp.BenchesInternal;
            HashSet<Thing> usedBenches = comp.UsedBenchesInternal;
            List<CraftPlan> ordered = OrderCandidates(comp);

            int pickNulls = 0;
            int claimFails = 0;
            List<Thing> candidateBenches = TmpCandidateBenches;

            for (int i = 0; i < ordered.Count && budget > 0 && freeSlots > 0; i++)
            {
                CraftPlan plan = ordered[i];
                if (plan == null)
                {
                    continue;
                }
                comp.RefreshTargetStateIfStale(plan, map);
                if (!plan.Maintained || !plan.CanStartNewWork)
                {
                    ClearPlanBlock(plan);
                    continue;
                }

                List<CraftLine> lines = plan.lines;
                int demand = CompBillAutomation.DemandLines(plan);
                int want = Mathf.Min(parallelCap, demand);
                if (lines.Count >= want)
                {
                    continue;
                }

                PlanState state = StateOf(plan);
                if (now < state.NextProbeTick)
                {
                    continue;
                }

                RecipeDef recipe = plan.recipe;
                if (recipe == null)
                {
                    continue;
                }

                // Collect free, usable, non-colonist-reserved benches for this recipe.
                candidateBenches.Clear();
                int totalForRecipe = 0;
                int usableForRecipe = 0;
                int colonistBusy = 0;
                int proxyBusy = 0;

                if (benches != null)
                {
                    for (int b = 0; b < benches.Count; b++)
                    {
                        Thing bench = benches[b];
                        if (bench == null || bench.Destroyed || !bench.Spawned || !CompBillAutomation.CanCraft(bench, recipe))
                        {
                            continue;
                        }
                        totalForRecipe++;
                        if (!CompBillAutomation.BenchUsable(bench))
                        {
                            continue;
                        }
                        usableForRecipe++;
                        if (usedBenches.Contains(bench) || !IsBenchFree(map, bench))
                        {
                            proxyBusy++;
                            continue;
                        }
                        if (map.reservationManager != null && map.reservationManager.IsReservedByAnyoneOf(bench, Faction.OfPlayer))
                        {
                            colonistBusy++;
                            continue;
                        }
                        candidateBenches.Add(bench);
                    }
                }

                int jitterSeed = (comp.parent != null ? comp.parent.thingIDNumber : 0) ^ (recipe.shortHash * 17);
                if (candidateBenches.Count == 0)
                {
                    if (totalForRecipe == 0)
                    {
                        state.SetBlockBEB("DS_BA_NoBench", now, NoBenchBackoffTicks, NoBenchBackoffMaxTicks, jitterSeed);
                    }
                    else if (usableForRecipe == 0)
                    {
                        state.SetBlockBEB("DS_BA_BenchOff", now, NoBenchBackoffTicks, NoBenchBackoffMaxTicks, jitterSeed);
                    }
                    else if (colonistBusy > 0 && proxyBusy == 0)
                    {
                        state.SetBlockBEB("DS_BA_BenchBusy", now, TransientBackoffTicks, TransientBackoffMaxTicks, jitterSeed);
                    }
                    else
                    {
                        // All usable benches are genuinely busy crafting active work right now.
                        // Keep LastBlockKey cleared so UI shows "waiting for busy bench" instead of false error.
                        // Back off for TransientBackoffTicks; VBench() immediately wakes this plan on the exact tick a bench finishes.
                        state.LastBlockKey = null;
                        state.NextProbeTick = now + TransientBackoffTicks + ((jitterSeed & 0x7FFFFFFF) % 11);
                    }
                    continue;
                }

                // Atomic TryP(bench, ingredients) across candidate benches for this plan.
                string lastBenchSpecificBlock = null;
                for (int c = 0; c < candidateBenches.Count && budget > 0 && freeSlots > 0 && lines.Count < want; c++)
                {
                    Thing bench = candidateBenches[c];
                    budget--;

                    CraftLine tempLine = comp.MakeLine(plan, bench);
                    if (tempLine == null)
                    {
                        pickNulls++;
                        continue;
                    }

                    // Step 1: P(bench) in probe mode
                    if (!TryPBench(map, bench, comp, tempLine, true))
                    {
                        claimFails++;
                        tempLine.ClearAll();
                        continue;
                    }

                    // Step 2: P(ingredients) via BillProbe.TryAcquire
                    bool acquired = false;
                    try
                    {
                        acquired = BillProbe.TryAcquire(comp, plan, tempLine, map, w, now);
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorOnce("[DigitalStorage] 制作代理取活异常（5 秒后重试）：" + ex, 88113301);
                        tempLine.ClearAll();
                        VBench(map, bench, comp, tempLine, false);
                        state.SetBlock("DS_BA_NoBill", now + 300);
                        break;
                    }

                    if (acquired && tempLine.HasWork)
                    {
                        // COMMIT: both P(bench) and P(ingredients) succeeded!
                        CommitBench(map, bench, comp, tempLine);
                        lines.Add(tempLine);
                        usedBenches.Add(bench);
                        freeSlots--;
                        state.ClearBlock();
                        state.LastRunSeq = ++globalRunSeq;
                        lastBenchSpecificBlock = null;
                        continue;
                    }

                    // ROLLBACK IMMEDIATELY: V(ingredients) + V(bench) so bench is NEVER held while idle/blocked!
                    string blockKey = tempLine.BlockKey;
                    tempLine.ClearAll();
                    VBench(map, bench, comp, tempLine, false);

                    if (IsBenchSpecificBlock(blockKey))
                    {
                        // Try another free bench for this recipe if one exists.
                        lastBenchSpecificBlock = blockKey;
                        continue;
                    }

                    // Recipe/material/skill/research/claimed block: no other bench will fix this right now.
                    string resolvedKey = string.IsNullOrEmpty(blockKey) ? "DS_BA_NoBill" : blockKey;
                    if (IsMaterialBlock(blockKey))
                    {
                        state.SetBlockBEB(resolvedKey, now, MaterialBackoffBaseTicks, MaterialBackoffMaxTicks, jitterSeed);
                    }
                    else
                    {
                        state.SetBlockBEB(resolvedKey, now, TransientBackoffTicks, TransientBackoffMaxTicks, jitterSeed);
                    }
                    lastBenchSpecificBlock = null;
                    break;
                }

                if (!string.IsNullOrEmpty(lastBenchSpecificBlock) && lines.Count == 0)
                {
                    state.SetBlockBEB(lastBenchSpecificBlock, now, TransientBackoffTicks, TransientBackoffMaxTicks, jitterSeed);
                }
            }

            comp.SetPickStats(pickNulls, claimFails);
        }

        private static void ReleaseLinePV(CompBillAutomation comp, Map map, List<CraftLine> lines, int index, bool broadcastWakeup, RecipeDef completedRecipe)
        {
            if (lines == null || index < 0 || index >= lines.Count)
            {
                return;
            }
            CraftLine line = lines[index];
            Thing bench = (line != null) ? line.Bench : null;

            if (line != null)
            {
                line.ClearAll();
            }
            lines.RemoveAt(index);

            if (bench != null)
            {
                if (comp.UsedBenchesInternal != null)
                {
                    comp.UsedBenchesInternal.Remove(bench);
                }
                VBench(map, bench, comp, line, broadcastWakeup, completedRecipe);
            }
        }

        private static bool IsMaterialBlock(string blockKey)
        {
            return blockKey == "DS_BA_Block_Material" || blockKey == "DS_BA_NoCoreMaterial";
        }

        private static bool IsBenchSpecificBlock(string blockKey)
        {
            return blockKey == "DS_BA_Block_Spot" ||
                   blockKey == "DS_BA_BenchBusy" ||
                   blockKey == "DS_BA_BenchOff" ||
                   blockKey == "DS_BA_Block_Unsupported";
        }
    }
}
