using System.Collections.Generic;
using RimWorld;
using Verse;

namespace DigitalStorage.AI
{
    /// <summary>
    /// <b>"哪些配方能做"的索引</b> —— 面板菜单里的可选项就来自这里。
    ///
    /// <para>用户拍板："有该工作台才解锁该 bill" ⇒ 解锁判据 = 13×13 范围内**存在**能承载该配方的建筑类型
    /// （<c>ThingDef.recipes</c>，即该建筑能做的配方表）。**工作台上不需要真的有一条 bill**，
    /// 也不管它当前是否通电 —— 解锁是"你拥有这种机器"，生产线才要求"这台机器现在能用"。</para>
    ///
    /// <para>按 <c>ThingDef</c> 缓存：一个存档里台子类型就那么几种，缓存后每次扫描只是并集。</para>
    /// </summary>
    internal static class CraftUnlocks
    {
        /// <summary>某个工作台 def 能做的全部配方（已过滤掉不该出现的）。</summary>
        /// <remarks>
        /// <b>2026-10-21 起不再按 def 永久缓存。</b>Mines 2.0 这类 mod 在启动钩子 / 游戏组件里
        /// **运行时**往 <c>DefDatabase&lt;RecipeDef&gt;</c> 注册配方，然后反射清掉
        /// <c>ThingDef.allRecipesCached</c>（见其 <c>MineRecipes.InvalidateBillMenu</c>）。
        /// 我们若在它注册之前读过一次并永久缓存，就会把"当时还是空表"的结果钉死，
        /// 之后面板里永远没有这批配方（社区兼容：`Cain.Mineshaft` 的矿场配方）。
        /// <para><c>ThingDef.AllRecipes</c> 自己仍是惰性缓存，读一次很便宜；这里只是重新过滤。</para>
        /// </remarks>
        public static List<RecipeDef> For(ThingDef benchDef)
        {
            List<RecipeDef> list = new List<RecipeDef>();
            // ⚠️ 必须用 AllRecipes 而不是 def.recipes：XML 里 <recipes> 通常只写显式的几个，
            //    工作台的配方绝大多数来自"产品 def 上的 <recipeMaker> + recipeUsers"这一路，
            //    只有 AllRecipes 会把两路合并（ThingDef.cs:545-570 的第二趟扫描就是干这个的）。
            //    ⚠️ AllRecipes 返回的是它自己的缓存表，**只能读，不能改**。
            List<RecipeDef> defs = benchDef.AllRecipes;
            if (defs != null)
            {
                for (int i = 0; i < defs.Count; i++)
                {
                    RecipeDef r = defs[i];
                    if (IsAutomationCandidate(r)) list.Add(r);
                }
            }
            return list;
        }

        /// <summary>
        /// 能让自动化做的配方要满足：
        /// <list type="number">
        /// <item><b>真的产出东西</b> —— 有 <c>products</c> 或有 <c>specialProducts</c>（熔炼/屠宰/切石）。
        ///   手术、植入体这类 <c>products</c> 为空的配方在建筑上本来也不会出现，这里再挡一道。</item>
        /// <item><b>未完成品（UFT）配方：现在能做</b> —— <c>UsesUnfinishedThing</c>（衣物、雕塑、艺术，
        ///   以及 mod 的同类配方）。做法见 <see cref="BillProbe"/> 的 <c>WorkAmountFor</c>：原版把 UFT
        ///   当作"跨 job 的进度载体"，而制作代理的进度本来就存在 <c>CraftLine</c> 上、一轮做完
        ///   ⇒ <b>代理不造 UFT，直接出成品</b>（不会在地上留半成品、也不会出现"幽灵作者"的报废件）。</item>
        /// <item><b>不是手术</b> —— 手术配方的 <c>recipeUsers</c> 是人不是建筑，正常进不来，
        ///   但 mod 可能塞进来，挡一道便宜。</item>
        /// </list>
        /// 注意：**研究门槛（<c>RecipeDef.AvailableNow</c>）不在这里过滤** —— 它随研究进度变化，
        /// 而本方法按 def 缓存。研究门槛在 <see cref="MenuRecipes"/> 每次扫描时过滤。
        /// <para>
        /// <b>2026-10-18 起允许 <c>UsesUnfinishedThing</c>（原版仿生体一整类）</b>：以前挡掉它们，
        /// 结果「精密装配台能做的 60 条配方里 57 条看不见」。现在按「一步成型」处理 ——
        /// 不造未完成品（<c>UnfinishedThing</c>），直接调 <c>GenRecipe.MakeRecipeProducts</c> 出最终产物
        /// （原版这条链本来就是「造 UFT → 再加工完成」，两段消耗的是同一批原料；
        /// <c>MakeRecipeProducts</c> 只看 <c>recipeDef.products</c>，不关心 UFT，所以跳过第一段是安全的）。
        /// </para>
        /// </summary>
        internal static bool IsAutomationCandidate(RecipeDef r)
        {
            if (r == null) return false;
            // ⚠️ 这里**故意不再**挡 r.UsesUnfinishedThing（旧版是 `if (r.UsesUnfinishedThing) return false;`）。
            //    UFT 配方改由 BillProbe 按"一步做到成品"的方式支持；不要把它加回来。
            if (r.IsSurgery) return false;
            bool produces = (r.products != null && r.products.Count > 0)
                || (r.specialProducts != null && r.specialProducts.Count > 0);
            return produces;
        }

        /// <summary>
        /// 面板菜单的最终列表：范围内所有台子类型的配方并集，再逐个过滤研究门槛，按名字排序。
        /// <paramref name="benchDefs"/> 是本次扫描到的台子 def 集合。
        /// </summary>
        public static void MenuRecipes(HashSet<ThingDef> benchDefs, List<RecipeDef> outList)
        {
            MenuRecipes(benchDefs, outList, null);
        }

        /// <summary>
        /// 同上，另外把<b>「只差研究」</b>的配方收进 <paramref name="lockedOut"/>。
        ///
        /// <para><b>为什么要露出来</b>（社区兼容：Mines 2.0）：矿场建筑本身没有研究前置
        /// （<c>MinesAutomated_ThingDef_Mine</c> 不写 <c>researchPrerequisites</c>），
        /// 但它的每一条配方都带 <c>researchPrerequisite = MinesAutomated_ResearchProjectDef_minecraft</c>。
        /// 玩家造好矿场、打开制作代理面板却一条配方都看不到，界面上没有任何解释
        /// （原版 <c>ITab_Bills</c> 同样是直接隐藏）—— 于是被当成"不兼容"。
        /// 这里把这类配方单独留在 <c>LockedRecipes</c> 里，面板灰显 + 写清缺哪项研究。</para>
        /// </summary>
        public static void MenuRecipes(HashSet<ThingDef> benchDefs, List<RecipeDef> outList, List<RecipeDef> lockedOut)
        {
            outList.Clear();
            if (lockedOut != null) lockedOut.Clear();
            if (benchDefs == null || benchDefs.Count == 0) return;

            EnsureRecipeUsersIndexFresh();
            HashSet<RecipeDef> seen = tmpSeen;
            seen.Clear();
            foreach (ThingDef def in benchDefs)
            {
                if (def == null) continue;
                List<RecipeDef> rs = def.AllRecipes;
                if (rs != null)
                {
                    for (int i = 0; i < rs.Count; i++)
                    {
                        RecipeDef r = rs[i];
                        if (r == null || !IsAutomationCandidate(r) || !seen.Add(r)) continue;
                        if (!r.AvailableNow)                // 研究 / meme / ideo 门槛
                        {
                            // 只收"纯研究门槛"的（好解释）；meme/意识形态之类继续隐藏
                            if (lockedOut != null && ResearchLock(r) != null) lockedOut.Add(r);
                            continue;
                        }
                        outList.Add(r);
                    }
                }

                // 通用兼容：O(1) 查预建 recipeUsers 索引并入挂在该工作台上的自定义/Mod 配方，避免全库遍历。
                List<RecipeDef> extra;
                if (recipesByUser.TryGetValue(def, out extra))
                {
                    for (int i = 0; i < extra.Count; i++)
                    {
                        RecipeDef r = extra[i];
                        if (r == null || !seen.Add(r)) continue;
                        if (!r.AvailableNow)
                        {
                            if (lockedOut != null && ResearchLock(r) != null) lockedOut.Add(r);
                            continue;
                        }
                        outList.Add(r);
                    }
                }
            }
            seen.Clear();
            outList.Sort(cachedLabelComparison);
            if (lockedOut != null)
            {
                lockedOut.Sort(cachedLabelComparison);
            }
        }

        /// <summary>研究进度变更时递增版本号，驱动制作代理配方菜单缓存按需失效。</summary>
        internal static void BumpResearchVersion()
        {
            researchVersion++;
        }

        internal static int ResearchVersion
        {
            get { return researchVersion; }
        }

        /// <summary>轻量指纹：检测运行时动态注入配方（如 Mines 2.0 清空 ThingDef.allRecipesCached）。</summary>
        internal static int AllRecipesFingerprint(HashSet<ThingDef> benchDefs)
        {
            int sum = 0;
            if (benchDefs == null) return sum;
            foreach (ThingDef def in benchDefs)
            {
                List<RecipeDef> rs = (def != null) ? def.AllRecipes : null;
                if (rs != null) sum += rs.Count;
            }
            return sum;
        }

        private static void EnsureRecipeUsersIndexFresh()
        {
            List<RecipeDef> allDefs = DefDatabase<RecipeDef>.AllDefsListForReading;
            int count = (allDefs != null) ? allDefs.Count : 0;
            if (indexedRecipeDbCount == count) return;

            recipesByUser.Clear();
            indexedRecipeDbCount = count;
            if (allDefs == null) return;

            for (int i = 0; i < count; i++)
            {
                RecipeDef r = allDefs[i];
                if (r == null || r.ProducedThingDef == null || !IsAutomationCandidate(r)) continue;
                List<ThingDef> users = r.recipeUsers;
                if (users == null || users.Count == 0) continue;
                for (int j = 0; j < users.Count; j++)
                {
                    ThingDef u = users[j];
                    if (u == null) continue;
                    List<RecipeDef> list;
                    if (!recipesByUser.TryGetValue(u, out list))
                    {
                        list = new List<RecipeDef>();
                        recipesByUser[u] = list;
                    }
                    list.Add(r);
                }
            }
        }

        private static string GetSortKey(RecipeDef r)
        {
            if (r == null) return string.Empty;
            string key;
            if (!sortKeyCache.TryGetValue(r, out key))
            {
                key = r.LabelCap.ToString();
                if (key == null) key = r.defName ?? string.Empty;
                sortKeyCache[r] = key;
            }
            return key;
        }

        private static readonly Dictionary<ThingDef, List<RecipeDef>> recipesByUser =
            new Dictionary<ThingDef, List<RecipeDef>>();
        private static readonly Dictionary<RecipeDef, string> sortKeyCache =
            new Dictionary<RecipeDef, string>();
        private static readonly System.Comparison<RecipeDef> cachedLabelComparison =
            delegate(RecipeDef a, RecipeDef b)
            {
                return string.Compare(GetSortKey(a), GetSortKey(b), System.StringComparison.Ordinal);
            };
        private static int indexedRecipeDbCount = -1;
        private static int researchVersion;

        /// <summary>这条配方被哪项研究挡着（不差研究 ⇒ null）。</summary>
        public static ResearchProjectDef ResearchLock(RecipeDef r)
        {
            if (r == null) return null;
            if (r.researchPrerequisite != null && !r.researchPrerequisite.IsFinished) return r.researchPrerequisite;
            if (r.researchPrerequisites != null)
            {
                for (int i = 0; i < r.researchPrerequisites.Count; i++)
                {
                    ResearchProjectDef p = r.researchPrerequisites[i];
                    if (p != null && !p.IsFinished) return p;
                }
            }
            return null;
        }

        private static readonly HashSet<RecipeDef> tmpSeen = new HashSet<RecipeDef>();

        /// <summary>
        /// <b>「为什么只显示这么几个配方」的现场证据</b>（社区反馈 2026-10-18 第 5 条）。
        ///
        /// <para>面板底部原来只有"台子 N 台 / 可做配方 M 个"，玩家看不出剩下的去哪了：
        /// 是被研究挡了、被"需要未完成品"挡了，还是这台机器本来就没那么多配方。
        /// 这里按原版同一个口径（<c>ThingDef.AllRecipes</c>）把候选拆成三段报数。</para>
        /// </summary>
        public static void Survey(HashSet<ThingDef> benchDefs, out int total, out int unsupported,
            out int researchLocked, out int available)
        {
            total = 0;
            unsupported = 0;
            researchLocked = 0;
            available = 0;
            if (benchDefs == null || benchDefs.Count == 0) return;

            HashSet<RecipeDef> seen = tmpSeen;
            seen.Clear();
            foreach (ThingDef def in benchDefs)
            {
                List<RecipeDef> rs = def.AllRecipes;
                if (rs == null) continue;
                for (int i = 0; i < rs.Count; i++)
                {
                    RecipeDef r = rs[i];
                    if (r == null || !seen.Add(r)) continue;
                    total++;
                    if (!IsAutomationCandidate(r)) { unsupported++; continue; }
                    if (!r.AvailableNow) { researchLocked++; continue; }
                    available++;
                }
            }
            seen.Clear();
        }
    }
}
