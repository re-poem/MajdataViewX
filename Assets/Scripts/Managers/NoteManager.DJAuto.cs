using MajdataViewX.Base;
using MajdataViewX.Notes;
using MajdataViewX.Types.Input;
using MajdataViewX.Types.Rendering;
using MajdataViewX.Utils;
using MajdataViewX.Utils.Extensions;
using System.Collections.Generic;
using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using static MajdataViewX.Base.MajBurst;

namespace MajdataViewX.Managers
{
    public partial class NoteManager
    {
        // 同一 timing 内收集到的 touch 类引用（指向 touches/touchHolds 的 index），LoadTiming 末尾做双圆预合并后写入 infos。
        private NativeList<DJAutoTouchInfo> _djAutoTouchInfosThisTiming = new(64, Allocator.Persistent);
        // touch 组合(sensor 子集掩码) -> 双圆手法的缓存（NativeHashMap 支持动态扩容，随 Load 复用：每次加载前 Clear，OnDestroy 时 Dispose）
        private readonly NativeHashMap<ulong, TwoCircleBest> _touchComboCache = new(256, Allocator.Persistent);


        NativeArray<DJAutoHand> _djAutoHands = new(2, Allocator.Persistent);
        // plays 已按 StartTime 排序：指向下一个尚未处理的 play，避免每帧从头扫描
        NativeArray<int> _djAutoNextPlay = new(1, Allocator.Persistent);

        // ===== 放手时机 =====
        public const float DJAUTO_TAP_RELEASE_TIME_SEC = 0.022f;
        public const float DJAUTO_HOLD_RELEASE_TIME_SEC = 0.022f;
        public const float DJAUTO_TOUCH_RELEASE_TIME_SEC = 0.022f;
        public const float DJAUTO_TOUCHHOLD_RELEASE_TIME_SEC = 0.022f;
        /// <summary>DJAuto打星星的放手时机（判定后）</summary>
        public const float DJAUTO_SLIDE_RELEASE_DELAY_SEC = 6 * MajCtx.FRAME_LENGTH_SEC;

        // ===== 击打参数 =====
        /// <summary>Tap/Hold外键默认击打半径</summary>
        public const float DJAUTO_BTN_DEFAULT_RADIUS = MajPos.MAIN_RADIUS + DJAUTO_HAND_RADIUS * 2 + 0.5f;

        /// <summary>Tap/Hold/Slide默认尺寸</summary>
        public const float DJAUTO_HAND_RADIUS = 0.45f;
        /// <summary>Wifi默认尺寸</summary>
        public const float DJAUTO_WIFI_RADIUS = 1.00f;
        /// <summary>所有 DJAuto 手最大半径</summary>
        public const float DJAUTO_HAND_MAX_RADIUS = 1.80f;

        // ===== CombineTouchThisTiming 覆盖圆计算系数 =====
        /// <summary>长 touchhold 重算手位的间隔阈值：相邻 endtime gap >= 此值则断开新段、重新算圆。</summary>
        private const float TOUCH_HIT_RESIZE_HAND_THRESHOLD = 10f * MajCtx.FRAME_LENGTH_SEC;
        /// <summary>一组touch(hold)中，当存在end time大于start+此值的项时，重算一次手位。之后的重算有所不同</summary>
        private const float TOUCH_HIT_SHORT_SPLIT_THRESHOLD = 5f * MajCtx.FRAME_LENGTH_SEC + (float)MajGeo.Epsilon;
        /// <summary>双圆枚举的 3 点最小覆盖圆候选仅在 n ≤ 此值时启用。大 n 降级为 1/2 点候选以保全性能。</summary>
        private const int TWO_CIRCLE_3_POINT_CANDIDATE_MAX_N = 16;



        /// <summary>
        /// plays 排序键：StartTime 升序，同 StartTime 下 Hit 优先于 Swipe
        /// （供按时间顺序认领时保持稳定顺序）。
        /// </summary>
        private struct DJAutoPlayStartTimeComparer : IComparer<DJAutoPlayData>
        {
            [BurstCompile]
            public int Compare(DJAutoPlayData a, DJAutoPlayData b)
            {
                int c = a.StartTime.CompareTo(b.StartTime);
                if (c != 0) return c;
                // Hit=1 < Swipe=2，升序即 Hit 优先；NoneOrFinished=0 不会出现在 plays 中
                return ((byte)a.Type).CompareTo((byte)b.Type);
            }
        }



        #region CombineTouchThisTiming

        /// <summary>
        /// 本 timing 的 touch hit 双圆预合并：双手只有两只，用最多两个覆盖圆覆盖本 timing 尽量多的 touch 落点。
        /// 半径上限 DJAUTO_HAND_MAX_RADIUS、下限 DJAUTO_HAND_RADIUS；
        /// 超上限废弃；覆盖不到的点不生成 hit -> Miss。
        ///
        /// 全部计算（sensor 掩码缓存查询/写入 + 四圆枚举 + 写 plays）都在 <see cref="CombineTouchHitsJob"/> 里
        /// 以 Burst 真正编译执行（Run 同步）。缓存是 NativeHashMap（随 Load 复用，Load 开头 Clear），
        /// job 内自包含读写，主线程不参与。
        /// </summary>
        private void CombineTouchHitsThisTiming()
        {
            var touchInfos = _djAutoTouchInfosThisTiming;
            int n = touchInfos.Length;
            if (n == 0) return;
            if (n == 1)
            {
                var r = touchInfos[0];
                var sensor = r.Sensor;
                var pos = MajPos.GetSensorJudgePos(sensor);
                plays.Add(new DJAutoPlayData(
                    pos,
                    DJAUTO_HAND_RADIUS,
                    r.StartTime,
                    r.EndTime));
                touchInfos.Clear();
                return;
            }

            new CombineTouchHitsJob
            {
                infos = touchInfos.AsArray(),
                plays = plays,
                handRadius = DJAUTO_HAND_RADIUS,
                maxRadius = DJAUTO_HAND_MAX_RADIUS,
                cache = _touchComboCache,
            }.Run();

            touchInfos.Clear();
        }

        /// <summary>
        /// 本 timing 的双圆预合并 Burst Job：先在 NativeHashMap 里按 sensor 掩码查/写双圆结果
        /// （first + 剩余点 second 两级缓存，与旧托管 Dictionary 语义一致），再按四圆/双圆把 hit 写进 plays。
        /// Load 是同步主线程流程（plays 之后还要 Sort/Bind），用 Run() 同步执行。
        /// </summary>
        [BurstCompile]
        private struct CombineTouchHitsJob : IJob
        {
            [ReadOnly] public NativeArray<DJAutoTouchInfo> infos;
            public NativeList<DJAutoPlayData> plays;
            public float handRadius;
            public float maxRadius;
            public NativeHashMap<ulong, TwoCircleBest> cache;

            public void Execute()
            {
                var four = ComputeFourCircleBurst(infos, cache, handRadius, maxRadius);
                CombineTouchHitsBurst(infos, four, handRadius, maxRadius, ref plays);
            }
        }

        /// <summary>四圆 = 两次双圆（NativeHashMap 缓存复用）：first 覆盖最多点，second 覆盖 first 之外的剩余点。</summary>
        [BurstCompile]
        private static FourCircleBest ComputeFourCircleBurst(
            NativeArray<DJAutoTouchInfo> infos,
            NativeHashMap<ulong, TwoCircleBest> cache,
            float handRadius, float maxRadius)
        {
            var first = GetOrComputeTwoCircleBurst(infos, cache, handRadius, maxRadius);
            var four = new FourCircleBest { First = first };

            int n = infos.Length;
            var remaining = new NativeList<DJAutoTouchInfo>(n, Allocator.Temp);
            for (int i = 0; i < n; i++)
            {
                var r = infos[i];
                var pos = r.Pos;
                bool covered = (first.HasC1 && math.distance(pos, first.C1) <= first.R1 + MajGeo.Epsilon)
                            || (first.HasC2 && math.distance(pos, first.C2) <= first.R2 + MajGeo.Epsilon);
                if (!covered) remaining.Add(r);
            }
            if (remaining.Length > 0)
                four.Second = GetOrComputeTwoCircleBurst(remaining.AsArray(), cache, handRadius, maxRadius);
            remaining.Dispose();
            return four;
        }

        /// <summary>sensor 子集掩码池化：重复 touch 模式直接复用双圆手法，只算新的（job 内执行，全程 Burst）。</summary>
        [BurstCompile]
        private static TwoCircleBest GetOrComputeTwoCircleBurst(
            NativeArray<DJAutoTouchInfo> infos,
            NativeHashMap<ulong, TwoCircleBest> cache,
            float handRadius, float maxRadius)
        {
            ulong mask = ComputeSensorMask(infos);
            if (cache.TryGetValue(mask, out var best))
                return best;
            best = ComputeTwoCircle(infos, handRadius, maxRadius);
            cache.TryAdd(mask, best);
            return best;
        }


        [BurstCompile]
        private static ulong ComputeSensorMask(NativeArray<DJAutoTouchInfo> infos)
        {
            ulong mask = 0;
            for (int i = 0; i < infos.Length; i++)
            {
                var r = infos[i];
                var sensor = r.Sensor;
                mask |= 1UL << (int)sensor;
            }
            return mask;
        }

        [BurstCompile]
        private static void CombineTouchHitsBurst(
            NativeArray<DJAutoTouchInfo> infos,
            FourCircleBest four,
            float handRadius,
            float maxRadius,
            ref NativeList<DJAutoPlayData> plays)
        {
            int n = infos.Length;
            // 同一 timing 内所有 touch 的 start time 相同，直接取。
            float startMin = infos[0].StartTime;
            float maxEnd = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                var end = infos[i].EndTime;
                if (end > maxEnd) maxEnd = end;
            }

            float split = startMin + TOUCH_HIT_SHORT_SPLIT_THRESHOLD;

            // 短段：四圆扫过（C1->C3 / C2->C4）或双圆静态（覆盖全部时）
            if (maxEnd <= split)
            {
                EmitShortSegment(ref plays, four, startMin, maxEnd);
                return;
            }

            // 长段：仅双圆静态（剩余 Miss）。第一段短按用 first.C1/C2。
            EmitCircles(ref plays, four.First, startMin, startMin + DJAUTO_TOUCH_RELEASE_TIME_SEC);

            // 长 touchhold（endtime > 阈值）按 endtime 升序排序。遍历中 gap >= TOUCH_HIT_RESIZE_HAND_THRESHOLD 断开：
            // 对「当前段及之后全部未结束的 hit」重新算一次双圆（= 前面遍历过的 + 后面未遍历的），
            // start 取上一段末（第一段为 split），end 取本段末（最后一个遍历到的最大 endtime）。如此往复到最后一个。
            var longs = new NativeList<DJAutoTouchInfo>(n, Allocator.Temp);
            for (int i = 0; i < n; i++)
                if (infos[i].EndTime > split) longs.Add(infos[i]);
            if (longs.Length > 0)
            {
                SortByEndTime(longs);
                int m = longs.Length;
                int segIndex = 0;
                float segBegin = split;
                for (int i = 1; i <= m; i++)
                {
                    float endIm1 = longs[i - 1].EndTime;
                    bool breakHere = i == m
                        || (longs[i].EndTime - endIm1) >= TOUCH_HIT_RESIZE_HAND_THRESHOLD;
                    if (!breakHere) continue;

                    int remLen = m - segIndex;
                    var rem = new NativeArray<DJAutoTouchInfo>(remLen, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    for (int j = 0; j < remLen; j++) rem[j] = longs[segIndex + j];
                    var segBest = ComputeTwoCircle(rem, handRadius, maxRadius);
                    EmitCircles(ref plays, segBest, segBegin, endIm1);
                    rem.Dispose();
                    segBegin = endIm1;
                    segIndex = i;
                }
            }
            longs.Dispose();
        }


        /// <summary>短段 emit：双圆覆盖全部则静态 hit，否则四圆扫过 = 每手两个端点 hit（零时长），updater 连按 On 移动实现扫过。</summary>
        [BurstCompile]
        private static void EmitShortSegment(
            ref NativeList<DJAutoPlayData> plays,
            FourCircleBest four, float startTime, float endTime)
        {
            var first = four.First;
            var second = four.Second;
            // 双圆已覆盖全部 -> 静态 hit
            if (!second.HasC1)
            {
                EmitCircles(ref plays, first, startTime, endTime);
                return;
            }
            // 四圆扫过：C1->C3 一条轨迹（两端零时长 hit，中间靠连按 On 移动扫过覆盖剩余点）
            if (first.HasC1)
            {
                plays.Add(new DJAutoPlayData(first.C1, first.R1, startTime, startTime + DJAUTO_TOUCH_RELEASE_TIME_SEC));
                plays.Add(new DJAutoPlayData(second.C1, second.R1, endTime, endTime + DJAUTO_TOUCH_RELEASE_TIME_SEC));
            }
            // C2->C4（有 C4 则扫过，否则 C2 静态）
            if (first.HasC2)
            {
                if (second.HasC2)
                {
                    plays.Add(new DJAutoPlayData(first.C2, first.R2, startTime, startTime + DJAUTO_TOUCH_RELEASE_TIME_SEC));
                    plays.Add(new DJAutoPlayData(second.C2, second.R2, endTime, endTime + DJAUTO_TOUCH_RELEASE_TIME_SEC));
                }
                else
                    plays.Add(new DJAutoPlayData(first.C2, first.R2, startTime, endTime));
            }
        }
        /// <summary>把最优两圆以统一的 startTime/endTime 写入 infos（0/1/2 个）。</summary>
        [BurstCompile]
        private static void EmitCircles(ref NativeList<DJAutoPlayData> plays, TwoCircleBest best, float startTime, float endTime)
        {
            if (best.HasC1)
                plays.Add(new DJAutoPlayData(best.C1, best.R1, startTime, endTime));
            if (best.HasC2)
                plays.Add(new DJAutoPlayData(best.C2, best.R2, startTime, endTime));
        }


        // pure math...



        /// <summary>
        /// 对给定子集做双圆枚举（1/2/3 点候选 + 第二圆尽量多管），返回最优两圆，不写 infos。
        /// 先按 Pos 去重：覆盖圆只关心位置，同位置的重复 touch 合成一个带计数的点。
        /// </summary>
        [BurstCompile]
        private static TwoCircleBest ComputeTwoCircle(
            NativeArray<DJAutoTouchInfo> infos,
            float handRadius, float maxRadius)
        {
            int n = infos.Length;
            var best = new TwoCircleBest { Max = float.MaxValue, Diff = float.MaxValue };
            if (n == 0) return best;

            // 同位置去重（带计数）：枚举只对 m 个不同位置做，覆盖分按计数累计，选优语义与不去重一致
            var posArr = new NativeArray<float2>(n, Allocator.Temp);
            var countArr = new NativeArray<int>(n, Allocator.Temp);
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                var p = infos[i].Pos;
                int k = 0;
                for (; k < m; k++)
                    if (math.all(posArr[k] == p)) break;
                if (k == m)
                {
                    posArr[m] = p;
                    countArr[m] = 1;
                    m++;
                }
                else countArr[k]++;
            }

            for (int i = 0; i < m; i++)
                ConsiderFirst(posArr, countArr, m, handRadius, maxRadius, new Circle { C = posArr[i], R = 0f }, ref best);
            for (int i = 0; i < m; i++)
                for (int j = i + 1; j < m; j++)
                    ConsiderFirst(posArr, countArr, m, handRadius, maxRadius, MinEnclosing2(posArr[i], posArr[j]), ref best);
            if (m <= TWO_CIRCLE_3_POINT_CANDIDATE_MAX_N)
                for (int i = 0; i < m; i++)
                    for (int j = i + 1; j < m; j++)
                        for (int k = j + 1; k < m; k++)
                            ConsiderFirst(posArr, countArr, m, handRadius, maxRadius, MinEnclosing3(posArr[i], posArr[j], posArr[k]), ref best);

            posArr.Dispose();
            countArr.Dispose();
            return best;
        }

        /// <summary>按 EndTime 升序插入排序（长 touchhold 通常很少，Burst 友好）。</summary>
        [BurstCompile]
        private static void SortByEndTime(NativeList<DJAutoTouchInfo> list)
        {
            for (int i = 1; i < list.Length; i++)
            {
                var key = list[i];
                float keyEnd = key.EndTime;
                int j = i - 1;
                while (j >= 0 && list[j].EndTime > keyEnd)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = key;
            }
        }

        [BurstCompile]
        private static void ConsiderFirst(
            NativeArray<float2> posArr, NativeArray<int> countArr, int n,
            float handRadius, float maxRadius,
            Circle first, ref TwoCircleBest best)
        {
            float r1 = math.max(first.R, handRadius);
            if (r1 > maxRadius) return;

            float2 cc = first.C;
            var remaining = new NativeList<float2>(n, Allocator.Temp);
            var remainingCounts = new NativeList<int>(n, Allocator.Temp);
            int covered1 = 0;
            for (int i = 0; i < n; i++)
            {
                if (math.distance(posArr[i], cc) > r1 + MajGeo.Epsilon)
                {
                    remaining.Add(posArr[i]);
                    remainingCounts.Add(countArr[i]);
                }
                else covered1 += countArr[i];
            }

            int covered;
            float maxR, diff, r2 = 0f;
            float2 c2 = default;
            bool hasC2;
            if (remaining.Length == 0)
            {
                covered = covered1;
                maxR = r1; diff = r1; hasC2 = false;
            }
            else
            {
                var sb = BestSingleCircle(remaining, remainingCounts, handRadius, maxRadius);
                r2 = sb.R;
                c2 = sb.C;
                covered = covered1 + sb.Cov;
                maxR = math.max(r1, r2);
                diff = math.abs(r1 - r2);
                hasC2 = true;
            }
            remaining.Dispose();
            remainingCounts.Dispose();

            // 同覆盖点数时优先单圆(hasC2=false)：一只手大圆覆盖 优于 两只手小圆覆盖，
            // 避免双圆的 r2 hit 在双手状态机里抢不到手被忽略、其覆盖的 touch miss
            if (covered > best.Covered
                || (covered == best.Covered && !hasC2 && best.HasC2)
                || (covered == best.Covered && hasC2 == best.HasC2 && (maxR < best.Max
                    || (math.abs(maxR - best.Max) < 1e-6f && diff < best.Diff))))
            {
                best.Covered = covered;
                best.Max = maxR;
                best.Diff = diff;
                best.HasC1 = true;
                best.C1 = cc; best.R1 = r1;
                best.C2 = c2; best.R2 = r2;
                best.HasC2 = hasC2;
            }
        }

        /// <summary>在 pts 中选 1 个 ≤MAX 的圆（1/2/3 点候选）覆盖 pts 中最多点（覆盖分按计数累计）。</summary>
        [BurstCompile]
        private static SingleBest BestSingleCircle(
            NativeList<float2> pts, NativeList<int> counts,
            float handRadius, float maxRadius)
        {
            float2 bestC = default;
            float bestR = float.MaxValue;
            int bestCov = 0;
            int n = pts.Length;

            for (int i = 0; i < n; i++)
                ConsiderSingle(pts, counts, n, handRadius, maxRadius, new Circle { C = pts[i], R = 0f }, ref bestC, ref bestR, ref bestCov);
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    ConsiderSingle(pts, counts, n, handRadius, maxRadius, MinEnclosing2(pts[i], pts[j]), ref bestC, ref bestR, ref bestCov);
            if (n <= TWO_CIRCLE_3_POINT_CANDIDATE_MAX_N)
                for (int i = 0; i < n; i++)
                    for (int j = i + 1; j < n; j++)
                        for (int k = j + 1; k < n; k++)
                            ConsiderSingle(pts, counts, n, handRadius, maxRadius, MinEnclosing3(pts[i], pts[j], pts[k]), ref bestC, ref bestR, ref bestCov);

            return new SingleBest { C = bestC, R = bestR, Cov = bestCov };
        }

        [BurstCompile]
        private static void ConsiderSingle(
            NativeList<float2> pts, NativeList<int> counts, int n,
            float handRadius, float maxRadius, Circle cand,
            ref float2 bestC, ref float bestR, ref int bestCov)
        {
            float r = math.max(cand.R, handRadius);
            if (r > maxRadius) return;
            int cov = 0;
            for (int i = 0; i < n; i++)
                if (math.distance(pts[i], cand.C) <= r + MajGeo.Epsilon) cov += counts[i];
            if (cov > bestCov || (cov == bestCov && r < bestR))
            {
                bestCov = cov;
                bestC = cand.C;
                bestR = r;
            }
        }

        [BurstCompile]
        private static Circle MinEnclosing2(float2 a, float2 b)
        {
            var c = (a + b) * 0.5f;
            return new Circle { C = c, R = math.distance(a, b) * 0.5f };
        }

        /// <summary>3 点最小覆盖圆：钝角/共线退化为最长边直径圆，否则外接圆。</summary>
        [BurstCompile]
        private static Circle MinEnclosing3(float2 a, float2 b, float2 c)
        {
            float d2_01 = math.distancesq(a, b);
            float d2_12 = math.distancesq(b, c);
            float d2_20 = math.distancesq(c, a);

            int longest = 0; float maxD2 = d2_01;
            if (d2_12 > maxD2) { longest = 1; maxD2 = d2_12; }
            if (d2_20 > maxD2) { longest = 2; maxD2 = d2_20; }

            float sumOther = longest switch
            {
                0 => d2_12 + d2_20,
                1 => d2_01 + d2_20,
                _ => d2_01 + d2_12,
            };
            if (maxD2 >= sumOther || maxD2 < 1e-12f)
            {
                return longest switch
                {
                    0 => MinEnclosing2(a, b),
                    1 => MinEnclosing2(b, c),
                    _ => MinEnclosing2(c, a),
                };
            }

            float ax = a.x, ay = a.y, bx = b.x, by = b.y, cx = c.x, cy = c.y;
            float d = 2f * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
            if (math.abs(d) < 1e-12f)
                return longest == 0 ? MinEnclosing2(a, b)
                    : longest == 1 ? MinEnclosing2(b, c) : MinEnclosing2(c, a);

            float a2 = ax * ax + ay * ay;
            float b2 = bx * bx + by * by;
            float c2 = cx * cx + cy * cy;
            float ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / d;
            float uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / d;
            var center = new float2(ux, uy);
            return new Circle { C = center, R = math.distance(center, a) };
        }

        [BurstCompile]
        private struct Circle { public float2 C; public float R; }
        [BurstCompile]
        private struct SingleBest
        {
            public float2 C;
            public float R;
            public int Cov;
        }
        [BurstCompile]
        private struct TwoCircleBest
        {
            public int Covered;
            public float Max, Diff;
            public bool HasC1, HasC2;
            public float2 C1, C2;
            public float R1, R2;
        }
        /// <summary>四圆 = 两次双圆：First(C1/C2) 覆盖最多点，Second(C3/C4) 覆盖剩余；Second.HasC1=false 表示双圆已覆盖全部。</summary>
        [BurstCompile]
        private struct FourCircleBest
        {
            public TwoCircleBest First;
            public TwoCircleBest Second;
        }

        [BurstCompile]
        internal struct DJAutoTouchInfo
        {
            public SensorType Sensor;
            public float2 Pos;
            public float StartTime;
            public float EndTime;
        }

        #endregion





        internal enum DJAutoHandState { Off, On }
        [BurstCompile]
        internal struct DJAutoHand
        {
            public float2 Pos;
            public readonly float Radius => Current.Radius;
            public DJAutoHandState State;
            public DJAutoPlayData Current;       // 当前正在执行的 play
        }

        /// <summary>重置双手到初始位（半径 2.4 = 主圆一半，平行 x 轴直径两端），空闲无目标。</summary>
        private void ResetDJAutoHands()
        {
            _djAutoHands[0] = new DJAutoHand { Pos = new float2(-2.4f, 0f), Current = default };
            _djAutoHands[1] = new DJAutoHand { Pos = new float2(2.4f, 0f), Current = default };
        }

        [BurstCompile]
        private unsafe struct PlayUpdateJob : IJob
        {
            public NativeArray<DJAutoPlayData> plays;
            public NativeArray<DJAutoHand> hands;          // [0]=left [1]=right
            public NativeArray<int> nextPlay;

            public void Execute()
            {
                var time = TimeData.NoteTime;
                UpdateHand(0, time);
                UpdateHand(1, time);
                AssignDuePlays(time);

                RenderAndTrigger(0);
                RenderAndTrigger(1);
            }

            /// <summary>推进单手当前 play 的位置，到点放手后清空。</summary>
            private void UpdateHand(int handIdx, float time)
            {
                if (hands[handIdx].Current.Type is DJAutoPlayType.NoneOrFinished) return;

                ref var hand = ref hands.ElementRef(handIdx);
                if (hand.Current.IsReleased(time))
                {
                    hand.State = DJAutoHandState.Off;
                    hand.Current = default;
                    return;
                }
                hand.Pos = hand.Current.GetCurPos(time);
            }

            /// <summary>按 StartTime 顺序认领到点的 play：有空闲手就执行，双手都忙则该 play 直接跳过（简单两手限制）。</summary>
            private void AssignDuePlays(float time)
            {
                int cursor = nextPlay[0];
                while (cursor < plays.Length)
                {
                    ref var p = ref plays.ElementRef(cursor);
                    if (p.StartTime > time) break;

                    int idx = cursor;
                    cursor++;

                    if (p.Type is DJAutoPlayType.NoneOrFinished) continue;
                    if (p.IsHandClaimed) continue;

                    p.IsHandClaimed = true;
                    plays[idx] = p;

                    if (time > p.EndTime) continue;  // 已经过了可执行时间

                    int freeHand = -1;
                    for (int h = 0; h < 2; h++)
                    {
                        if (hands[h].Current.Type is DJAutoPlayType.NoneOrFinished)
                        {
                            freeHand = h;
                            break;
                        }
                    }
                    if (freeHand < 0) continue;  // 两只手都占着，简单两手限制下直接跳过

                    ClaimPlay(freeHand, idx, time);
                }
                nextPlay[0] = cursor;
            }

            /// <summary>空闲手认领 play 并立即进入执行态。</summary>
            private void ClaimPlay(int handIdx, int playIdx, float time)
            {
                ref var hand = ref hands.ElementRef(handIdx);
                hand.Current = plays[playIdx];
                hand.State = DJAutoHandState.On;
                hand.Pos = hand.Current.GetCurPos(time);
            }

            /// <summary>渲染 + 触发：On 按当前 data 位置触发 sensor/按键并红手渲染，否则灰手。</summary>
            private void RenderAndTrigger(int handIdx)
            {
                var hand = hands[handIdx];
                if (hand.State is DJAutoHandState.On)
                {
                    InputData.HandleWorldPosInput(hand.Pos, hand.Radius);
                }
                else
                {
                    RenderHandOff(hand.Pos);
                }
            }

            /// <summary>Off 渲染灰色手圆（不触发 sensor）。</summary>
            private static void RenderHandOff(float2 pos)
            {
                if (!InputData.ShowHand) return;
                var idx = Interlocked.Increment(ref *InputData.HitWriteCountPtr) - 1;
                InputData.hitRender[idx] = new HitRenderData
                {
                    pos = pos,
                    radius = DJAUTO_HAND_RADIUS,
                    color = new float4(0.6f, 0.6f, 0.6f, 0.5f)
                };
            }
        }
    }
}
