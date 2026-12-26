using System;
using System.Collections.Generic;
using UnityEngine;

namespace COM3D2.Highheel.Plugin.Core
{
    /// <summary>
    /// 负责两件事：
    /// 1. 结合官方骨骼朝向点积与按自身腿长归一化的骨盆-脚高差，计算女仆的姿态衰减系数，避免坐/跪/躺时浮空；
    /// 2. 开启 UseManOffset 时，自动将男主与互动中的女仆配对并同步高度（若用户手动填写了非零
    ///    ManBodyOffset 或逐场景 ManBodyOffset，则优先使用手动值；为 0 时自动同步配对女仆的实时抬升）。
    ///
    /// Handles two things:
    /// 1. Scales a maid's body offset using the official bone-orientation dot product combined with a
    ///    leg-length-normalized pelvis-to-foot check so sitting/kneeling/lying poses do not float;
    /// 2. When UseManOffset is enabled, matches each man to their paired maid and syncs height (a non-zero
    ///    manual ManBodyOffset / per-scene override takes precedence; 0 falls back to auto-syncing the maid's lift).
    /// </summary>
    internal static class ManOffsetSync
    {
        // 按自身腿长（Thigh→Calf + Calf→Foot）归一化的骨盆-脚高差区间：
        // 约 0.45 倍腿长以下视为坐/跪/蹲（0），0.85 倍腿长以上视为站立（1），不依赖绝对身高/缩放。
        // Pelvis-to-foot gap normalized by the character's own leg length (Thigh->Calf + Calf->Foot):
        // <= 0.45 is sitting/kneeling/deep-squat (0), >= 0.85 is standing (1), independent of height/scale.
        private const float NormalizedGapMin = 0.45f;
        private const float NormalizedGapSpan = 0.40f;

        /// <summary>
        /// 对单个角色的 m_goOffset 施加可逆、无累积的局部空间垂直偏移。
        /// Applies a reversible, non-accumulating world-up offset to a character's m_goOffset in local space.
        /// </summary>
        private struct ReversibleOffset
        {
            private Transform offsetTransform;
            private Vector3 before;
            private Vector3 after;

            public bool Apply(Maid character, float y)
            {
                Suspend();

                if (y == 0f || float.IsNaN(y) || float.IsInfinity(y))
                    return false;

                var goOffset = character != null ? character.m_goOffset : null;
                if (!goOffset)
                    return false;

                var tr = goOffset.transform;
                var delta = Vector3.up * y;
                var parent = tr.parent;
                if (parent)
                    delta = parent.InverseTransformVector(delta);

                if (delta.sqrMagnitude >= 100f)
                    return false;

                before = tr.localPosition;
                after = before + delta;
                tr.localPosition = after;
                offsetTransform = tr;
                return true;
            }

            public void Suspend()
            {
                if (offsetTransform)
                {
                    var diff = offsetTransform.localPosition - after;
                    if (diff.sqrMagnitude < 1e-12f)
                        offsetTransform.localPosition = before;
                }

                offsetTransform = null;
            }

            public void ClearTracking()
            {
                offsetTransform = null;
            }
        }

        private sealed class MaidEntry
        {
            public Maid Maid;
            public float Lift;
            public bool HighHeelOffsetAllowed;
        }

        private sealed class ManActor
        {
            public Maid Character;
            public Maid Owner;
            public Maid Candidate;
            public int Rank;
            public float Lift;
            public bool Ambiguous;

            private ReversibleOffset appliedOffset;

            public void Offer(Maid partner, int priority)
            {
                if (priority < Rank)
                    return;

                if (priority == Rank && !ReferenceEquals(Candidate, partner))
                {
                    Ambiguous = true;
                }
                else if (priority > Rank)
                {
                    Ambiguous = false;
                    Rank = priority;
                    Candidate = partner;
                }
            }

            public void Apply(Maid source, float y)
            {
                if (appliedOffset.Apply(Character, y))
                {
                    Owner = source;
                    Lift = y;
                }
            }

            public void Suspend()
            {
                appliedOffset.Suspend();
            }

            public void ClearTracking()
            {
                appliedOffset.ClearTracking();
            }

            public void Restore()
            {
                appliedOffset.Suspend();
                Owner = null;
                Lift = 0f;
            }

            public void Clear()
            {
                Restore();
                Character = null;
                Candidate = null;
                Rank = 0;
                Ambiguous = false;
            }
        }

        private static readonly Dictionary<Maid, Maid> AssignedPartners = new();
        private static readonly List<Maid> StaleKeys = new();
        private static readonly List<MaidEntry> Maids = new(8);
        private static readonly List<ManActor> Men = new(8);
#if COM3D25_UNITY_2022
        private static readonly Dictionary<Maid, ReversibleOffset> MaidOffsets25 = new();
#endif

        private static int maidCount;
        private static int manCount;
        private static int lastFrame = -1;
        private static bool warned;

        /// <summary>
        /// 计算女仆当前的站立姿态衰减系数（0~1），结合两项与角色身高/体型无关的判据：
        /// 1. COM3D2.5 官方的骨骼朝向点积（脚骨 + 骨盆/大腿是否直立朝上）；
        /// 2. 骨盆到最低脚的高度差除以角色自身腿长（区分站立与深蹲/跪坐，适配不同身高和素体）。
        ///
        /// Computes the maid's stance attenuation factor (0..1) using two scale-independent checks:
        /// 1. The official COM3D2.5 bone-orientation dot product (foot + pelvis/thigh uprightness);
        /// 2. Pelvis-to-foot height normalized by the character's own leg length (separating standing
        ///    from sitting/kneeling/deep squats across all heights and body types).
        /// </summary>
        internal static float ComputeMaidStanceFactor(Maid maid, MaidTransforms transforms = null)
        {
            if (!maid || !maid.body0)
                return 0f;

            var body = maid.body0;
            var pelvis = body.Pelvis;
            var thighL = body.Thigh_L;
            var thighR = body.Thigh_R;
            if (!pelvis || !thighL || !thighR)
                return 0f;

            if (transforms == null && !Hooks.MaidTransforms.TryGetValue(body, out transforms))
                return 0f;

            if (transforms == null)
                return 0f;

            var footL = transforms.FootL;
            var footR = transforms.FootR;
            if (!footL || !footR)
                return 0f;

            // 1. 官方朝向点积（Vector3.Dot(Vector3.up, v) == v.y，参考 COM3D2.5 Maid.OffsetUpdate）
            // 1. Official bone orientation dot product (Vector3.Dot(Vector3.up, v) == v.y)
            var footUp = Mathf.Clamp01(Mathf.Max(footL.right.y, footR.right.y));
            if (footUp <= 0f)
                return 0f;

            var upperUp = Mathf.Clamp01(Mathf.Max(-pelvis.right.y, thighL.right.y, thighR.right.y));
            var orientationFactor = footUp * upperUp;
            if (orientationFactor <= 0f)
                return 0f;

            // 2. 按自身腿长归一化的骨盆-脚高差（缓存各骨骼坐标，避免重复读 Transform.position）
            // 2. Leg-length-normalized pelvis-to-foot gap (cache bone positions to avoid redundant P/Invoke)
            var footLPos = footL.position;
            var footRPos = footR.position;
            var gap = pelvis.position.y - Mathf.Min(footLPos.y, footRPos.y);
            if (gap <= 0f)
                return 0f;

            var calfL = body.Calf_L;
            var leftLen = 0f;
            if (calfL)
            {
                var calfLPos = calfL.position;
                leftLen = Vector3.Distance(thighL.position, calfLPos) + Vector3.Distance(calfLPos, footLPos);
            }

            var calfR = body.Calf_R;
            var rightLen = 0f;
            if (calfR)
            {
                var calfRPos = calfR.position;
                rightLen = Vector3.Distance(thighR.position, calfRPos) + Vector3.Distance(calfRPos, footRPos);
            }

            var legLength = Mathf.Max(leftLen, rightLen);
            if (legLength <= 1e-4f)
                return orientationFactor;

            var heightFactor = Mathf.Clamp01((gap / legLength - NormalizedGapMin) / NormalizedGapSpan);

            var result = orientationFactor * heightFactor;
            return float.IsNaN(result) || float.IsInfinity(result) ? 0f : result;
        }

        /// <summary>
        /// 计算女仆本帧应施加的实际离地高度（含场景配置与姿态衰减；EditMode 不衰减以便调值）。
        /// Computes the maid's effective lift for this frame (with scene override and stance attenuation;
        /// unattenuated in EditMode so tuning values is predictable).
        /// </summary>
        internal static float ComputeMaidLift(
            Maid maid,
            bool highHeelOffsetAllowed = true,
            ShoeConfig preResolvedConfig = null,
            MaidTransforms preResolvedTransforms = null)
        {
            var plugin = Plugin.Instance;
            if (plugin == null || plugin.Configuration == null || !plugin.Configuration.Enabled.Value)
                return 0f;

            if (!maid || maid.boMAN)
                return 0f;

            var body = maid.body0;
            if (!body || !body.isLoadedBody || !body.GetSlotVisible(TBody.SlotID.shoes))
                return 0f;

            var config = preResolvedConfig ?? Hooks.GetActiveConfig(body);
            if (config == null)
                return 0f;

            if (!plugin.EditMode && !highHeelOffsetAllowed)
                return 0f;

            var rawOffset = plugin.BodyOffsets.GetBodyOffsetForScene(
                Hooks.currentSceneName ?? string.Empty,
                PluginConfig.EnableGlobalPreSceneOffsetSettings.Value,
                config);

            if (rawOffset == 0f || float.IsNaN(rawOffset) || float.IsInfinity(rawOffset))
                return 0f;

            if (plugin.EditMode)
                return rawOffset;

            return rawOffset * ComputeMaidStanceFactor(maid, preResolvedTransforms);
        }

        internal static void BeginFrame()
        {
            if (manCount > 0)
            {
                for (var i = 0; i < manCount; i++)
                    Men[i].Clear();

                manCount = 0;
            }

            if (maidCount > 0)
            {
                for (var i = 0; i < maidCount; i++)
                {
                    Maids[i].Maid = null;
                    Maids[i].Lift = 0f;
                    Maids[i].HighHeelOffsetAllowed = false;
                }

                maidCount = 0;
            }

#if COM3D25_UNITY_2022
            // 2.5 女仆的偏移由 Hooks25.BeforeOffsetUpdate 在每次 OffsetUpdate 前按需撤销，
            // 正常启用状态下不在 BeginFrame 里误撤同帧刚施加的值；仅在插件关闭时统一还原。
            // In 2.5 each maid suspends her own offset in BeforeOffsetUpdate; only restore all here
            // when the plugin is disabled so we never wipe an offset already applied this frame.
            if (MaidOffsets25.Count > 0)
            {
                var plugin = Plugin.Instance;
                if (!plugin || plugin.Configuration == null || !plugin.Configuration.Enabled.Value)
                    RestoreAllMaidOffsets25();
            }
#endif
        }

        internal static void Reset()
        {
            BeginFrame();
            AssignedPartners.Clear();
#if COM3D25_UNITY_2022
            RestoreAllMaidOffsets25();
            MaidOffsets25.Clear();
            Hooks25.Reset();
#else
            HighHeelBodyOffset.Clean();
#endif
            lastFrame = -1;
        }

        internal static void OnShoeChanged(TBody body)
        {
            if (!body)
                return;

            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                if (actor.Owner && actor.Owner.body0 == body)
                    actor.Restore();
            }

#if COM3D25_UNITY_2022
            if (body.maid)
                RestoreMaidOffset25(body.maid);
#else
            HighHeelBodyOffset.SetBodyOffset(body, 0f);
#endif
        }

        internal static void DestroyBody(TBody body)
        {
            if (body)
                Forget(body.maid);
        }

        internal static void Forget(Maid who)
        {
            if (ReferenceEquals(who, null))
                return;

            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                if (ReferenceEquals(actor.Character, who) || ReferenceEquals(actor.Owner, who))
                    actor.Restore();
            }

#if COM3D25_UNITY_2022
            RestoreMaidOffset25(who);
            MaidOffsets25.Remove(who);
            Hooks25.ForgetMaid(who);
#else
            if (who && who.body0)
                HighHeelBodyOffset.SetBodyOffset(who.body0, 0f);
#endif

            AssignedPartners.Remove(who);
            StaleKeys.Clear();
            foreach (var pair in AssignedPartners)
            {
                if (!pair.Key || !pair.Value || ReferenceEquals(pair.Value, who))
                    StaleKeys.Add(pair.Key);
            }

            for (var i = 0; i < StaleKeys.Count; i++)
                AssignedPartners.Remove(StaleKeys[i]);

            StaleKeys.Clear();
        }

        internal static void Deactivate(CharacterMgr mgr, int index, bool isMan)
        {
            if (mgr == null || index < 0)
                return;

            var limit = isMan ? mgr.GetManCount() : mgr.GetMaidCount();
            if (index < limit)
                Forget(isMan ? mgr.GetMan(index) : mgr.GetMaid(index));
        }

        internal static void Bind(Maid man, Maid woman)
        {
            if (!man || !man.boMAN)
                return;

            if (woman && !woman.boMAN)
                AssignedPartners[man] = woman;
            else
                AssignedPartners.Remove(man);
        }

        internal static void ClearSlotBinding(MotionKagManager slot)
        {
            if (slot != null && slot.main_man)
                AssignedPartners.Remove(slot.main_man);
        }

#if COM3D25_UNITY_2022
        /// <summary>
        /// 判断原版 Maid.OffsetUpdate 是否会调用 SetPosOffsetDirect 覆写 m_goOffset.localPosition。
        /// Checks whether the official Maid.OffsetUpdate overwrites m_goOffset.localPosition via SetPosOffsetDirect.
        /// </summary>
        private static bool WillGameOverwriteOffset25(Maid character)
        {
            var body = character ? character.body0 : null;
            return body && (body.IsCrcBody || (character.boOffsetY && body.ToeL));
        }

        /// <summary>
        /// 2.5 女仆 OffsetUpdate 前处理：
        /// 仅当原版不会覆写 m_goOffset（旧素体且 boOffsetY == false）时才撤销上次写入以防累加；
        /// 否则仅清除跟踪状态、不写 localPosition，避免无谓把整棵骨骼树标 Dirty 触发多余矩阵重算。
        /// </summary>
        internal static void PrepareMaidOffsetUpdate25(Maid maid)
        {
            if (!maid || maid.boMAN || !MaidOffsets25.TryGetValue(maid, out var applied))
                return;

            if (WillGameOverwriteOffset25(maid))
                applied.ClearTracking();
            else
                applied.Suspend();

            MaidOffsets25[maid] = applied;
        }

        /// <summary>
        /// 若本帧 Tick 已算过该女仆的 Lift 且 highheeloffsetoff 状态一致，直接复用结果避免重复计算与读骨骼。
        /// Reuses the lift already computed by Tick this frame when the highheeloffsetoff state matches.
        /// </summary>
        internal static bool TryGetCachedMaidLift25(Maid maid, bool highHeelOffsetAllowed, out float lift)
        {
            if (lastFrame == Time.frameCount && maidCount > 0)
            {
                var entry = FindMaid(maid);
                if (entry != null && entry.HighHeelOffsetAllowed == highHeelOffsetAllowed)
                {
                    lift = entry.Lift;
                    return true;
                }
            }

            lift = 0f;
            return false;
        }

        /// <summary>
        /// 2.5 女仆 OffsetUpdate 后在局部空间施加可逆抬升，并同步更新同一帧里配对到她的男主。
        /// Applies a reversible local-space lift after OffsetUpdate and keeps any paired man in sync
        /// within the same frame.
        /// </summary>
        internal static void ApplyMaidOffset25(Maid maid, float lift)
        {
            if (!maid || maid.boMAN)
                return;

            if (lift == 0f)
            {
                RestoreMaidOffset25(maid);
            }
            else
            {
                MaidOffsets25.TryGetValue(maid, out var applied);
                if (applied.Apply(maid, lift))
                    MaidOffsets25[maid] = applied;
                else
                    MaidOffsets25.Remove(maid);
            }

            // 如果本帧 Tick 已经跑过，同步刷新女仆条目以及跟随她的男主，消除 OffsetUpdate 执行顺序差
            // If Tick already ran this frame, refresh the maid entry and any man following her
            if (lastFrame != Time.frameCount)
                return;

            var entry = FindMaid(maid);
            if (entry == null || Mathf.Approximately(entry.Lift, lift))
                return;

            entry.Lift = lift;

            var plugin = Plugin.Instance;
            if (!plugin || !PluginConfig.UseManOffset.Value || manCount == 0)
                return;

            var scene = Hooks.currentSceneName ?? string.Empty;
            var isGlobal = PluginConfig.EnableGlobalPreSceneOffsetSettings.Value;
            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                if (!actor.Ambiguous && ReferenceEquals(actor.Candidate, maid))
                    ApplySingleManOffset(plugin, actor, entry, scene, isGlobal);
            }
        }

        private static void RestoreMaidOffset25(Maid maid)
        {
            if (maid == null || !MaidOffsets25.TryGetValue(maid, out var applied))
                return;

            applied.Suspend();
            MaidOffsets25[maid] = applied;
        }

        private static void RestoreAllMaidOffsets25()
        {
            if (MaidOffsets25.Count == 0)
                return;

            StaleKeys.Clear();
            foreach (var pair in MaidOffsets25)
                StaleKeys.Add(pair.Key);

            for (var i = 0; i < StaleKeys.Count; i++)
            {
                var maid = StaleKeys[i];
                if (MaidOffsets25.TryGetValue(maid, out var applied))
                {
                    applied.Suspend();
                    if (maid)
                        MaidOffsets25[maid] = applied;
                    else
                        MaidOffsets25.Remove(maid);
                }
            }

            StaleKeys.Clear();
        }

        internal static void BeforeManOffset(Maid man)
        {
            if (manCount == 0 || lastFrame != Time.frameCount || !man || !man.boMAN)
                return;

            var actor = FindMan(man);
            if (actor != null && actor.Owner)
            {
                if (WillGameOverwriteOffset25(man))
                    actor.ClearTracking();
                else
                    actor.Suspend();
            }
        }

        internal static void AfterManOffset(Maid man)
        {
            if (manCount == 0 || lastFrame != Time.frameCount || !man || !man.boMAN)
                return;

            var actor = FindMan(man);
            if (actor != null && actor.Owner)
                actor.Apply(actor.Owner, actor.Lift);
        }
#endif

        internal static bool DidSyncMaidsThisFrame => lastFrame == Time.frameCount && manCount > 0;

        internal static void Tick()
        {
            if (!PluginConfig.UseManOffset.Value)
                return;

            var currentFrame = Time.frameCount;
            if (currentFrame == lastFrame)
                return;

            lastFrame = currentFrame;
            BeginFrame();

            var plugin = Plugin.Instance;
            if (!plugin || plugin.Configuration == null || !plugin.Configuration.Enabled.Value)
                return;

            try
            {
                var game = GameMain.Instance;
                if (!game || game.CharacterMgr == null)
                    return;

                var charMgr = game.CharacterMgr;

                // 先检查男主槽位（固定 7 槽）：场上没有活跃男主时直接返回，避免单人/舞蹈等场景扫描女仆槽位
                // Check man slots first (fixed 7 slots): bail out immediately when no active men exist
                var totalMen = charMgr.GetManCount();
                for (var i = 0; i < totalMen; i++)
                {
                    var man = charMgr.GetMan(i);
                    if (IsReady(man) && man.boMAN)
                        AddMan(man);
                }

                if (manCount == 0)
                    return;

                var totalMaids = charMgr.GetMaidCount();
                for (var i = 0; i < totalMaids; i++)
                {
                    var maid = charMgr.GetMaid(i);
                    if (!maid || maid.boMAN)
                        continue;

                    if (!IsReady(maid))
                    {
#if COM3D2
                        if (maid.body0)
                            HighHeelBodyOffset.SetBodyOffset(maid.body0, 0f);
#endif
                        continue;
                    }

                    var entry = AddMaid(maid);
#if COM3D25_UNITY_2022
                    var allowed = Hooks25.GetOriginalHighHeelOffsetOn(maid);
                    entry.HighHeelOffsetAllowed = allowed;
                    entry.Lift = ComputeMaidLift(maid, allowed);
#else
                    entry.HighHeelOffsetAllowed = true;
                    entry.Lift = ComputeMaidLift(maid);
                    HighHeelBodyOffset.SetBodyOffset(maid.body0, entry.Lift);
#endif
                }

                MatchMen(game);
                ApplyManOffsets(plugin);
            }
            catch (Exception ex)
            {
                BeginFrame();
                if (!warned)
                {
                    warned = true;
                    plugin.Logger.LogWarning($"HighHeel offset sync skipped: {ex}");
                }
            }
        }

        private static bool IsReady(Maid m)
        {
            return m && m.Visible && m.body0 && m.body0.isLoadedBody && m.m_goOffset;
        }

        private static MaidEntry AddMaid(Maid maid)
        {
            if (maidCount == Maids.Count)
                Maids.Add(new MaidEntry());

            var entry = Maids[maidCount++];
            entry.Maid = maid;
            entry.Lift = 0f;
            return entry;
        }

        private static ManActor AddMan(Maid man)
        {
            if (manCount == Men.Count)
                Men.Add(new ManActor());

            var actor = Men[manCount++];
            actor.Character = man;
            return actor;
        }

        private static MaidEntry FindMaid(Maid who)
        {
            for (var i = 0; i < maidCount; i++)
            {
                if (ReferenceEquals(Maids[i].Maid, who))
                    return Maids[i];
            }

            return null;
        }

        private static ManActor FindMan(Maid who)
        {
            for (var i = 0; i < manCount; i++)
            {
                if (ReferenceEquals(Men[i].Character, who))
                    return Men[i];
            }

            return null;
        }

#if COM3D25_UNITY_2022
        private static Maid GetBodyIKTarget(Maid m)
        {
            var fullBodyIK = m.body0.fullBodyIK;
            if (fullBodyIK == null || fullBodyIK.bodyOffsetCtrl == null)
                return null;

            var pointIKData = fullBodyIK.bodyOffsetCtrl.pointIKData;
            if (pointIKData == null || !pointIKData.isIKExecNotWeight0 || pointIKData.curTargetData == null)
                return null;

            return pointIKData.curTargetData.targetChara;
        }
#endif

        private static int ExtractClipStemLength(string name, char role)
        {
            if (string.IsNullOrEmpty(name))
                return -1;

            var end = name.IndexOf(".anm", StringComparison.OrdinalIgnoreCase);
            if (end < 0)
                end = name.Length;

            if (end > 0 && name[end - 1] >= '1' && name[end - 1] <= '9')
                end--;

            if (end < 3 || name[end - 2] != '_' || char.ToLowerInvariant(name[end - 1]) != role)
                return -1;

            return end - 2;
        }

        private static void TryPairedClip(ManActor actor)
        {
            var manClip = actor.Character.body0.LastAnimeFN;
            var stemLen = ExtractClipStemLength(manClip, 'm');
            if (stemLen <= 0)
                return;

            for (var i = 0; i < maidCount; i++)
            {
                var woman = Maids[i].Maid;
                var womanClip = woman.body0.LastAnimeFN;
                if (ExtractClipStemLength(womanClip, 'f') == stemLen &&
                    string.Compare(manClip, 0, womanClip, 0, stemLen, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    actor.Offer(woman, 10);
                }
            }
        }

        private static void MatchMen(GameMain game)
        {
            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                var man = actor.Character;

#if COM3D25_UNITY_2022
                var ikTarget = GetBodyIKTarget(man);
                if (ikTarget && !ikTarget.boMAN)
                    actor.Offer(ikTarget, 90);
#endif

                if (AssignedPartners.TryGetValue(man, out var assigned) && assigned && !assigned.boMAN)
                    actor.Offer(assigned, 80);

                if (!string.IsNullOrEmpty(man.rotateLinkMaid))
                {
                    for (var j = 0; j < maidCount; j++)
                    {
                        var woman = Maids[j].Maid;
                        if (woman.status != null && man.rotateLinkMaid == woman.status.guid)
                            actor.Offer(woman, 60);
                    }
                }

#if COM3D25_UNITY_2022
                var fullBodyIK = man.body0.fullBodyIK;
                if (fullBodyIK != null && fullBodyIK.partnerList != null)
                {
                    foreach (var partner in fullBodyIK.partnerList)
                    {
                        if (partner && !partner.boMAN && FindMaid(partner) != null)
                            actor.Offer(partner, 40);
                    }
                }
#endif
            }

#if COM3D25_UNITY_2022
            for (var i = 0; i < maidCount; i++)
            {
                var woman = Maids[i].Maid;
                var target = GetBodyIKTarget(woman);
                if (target && target.boMAN)
                    FindMan(target)?.Offer(woman, 85);
            }
#endif

            var scriptMgr = game.ScriptMgr;
            if (scriptMgr != null && scriptMgr.kag_mot_dic != null)
            {
                foreach (var pair in scriptMgr.kag_mot_dic)
                {
                    var mot = pair.Value;
                    if (mot != null && mot.enabled && mot.main_man && mot.main_maid)
                        FindMan(mot.main_man)?.Offer(mot.main_maid, 70);
                }
            }

            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                if (actor.Rank == 0)
                    TryPairedClip(actor);
            }
        }

        private static void ApplyManOffsets(Plugin plugin)
        {
            var scene = Hooks.currentSceneName ?? string.Empty;
            var isGlobal = PluginConfig.EnableGlobalPreSceneOffsetSettings.Value;

            for (var i = 0; i < manCount; i++)
            {
                var actor = Men[i];
                var partnerEntry = !actor.Ambiguous && actor.Candidate ? FindMaid(actor.Candidate) : null;
                ApplySingleManOffset(plugin, actor, partnerEntry, scene, isGlobal);
            }
        }

        private static void ApplySingleManOffset(
            Plugin plugin,
            ManActor actor,
            MaidEntry partnerEntry,
            string scene,
            bool isGlobal)
        {
            actor.Restore();

            var partnerBody = partnerEntry != null ? partnerEntry.Maid.body0 : null;
            var manualOffset = plugin.BodyOffsets.GetManBodyOffsetForScene(scene, isGlobal, partnerBody);
            if (!float.IsNaN(manualOffset) && !float.IsInfinity(manualOffset) && manualOffset != 0f)
            {
                // 用户显式设置了非零 ManBodyOffset（含逐场景覆盖），优先使用手动值；
                // 非 EditMode 且已配对到女仆时：若女仆当前未穿高跟鞋/鞋槽隐藏/highheeloffsetoff（Lift == 0），
                // 男主也不应凭空抬起；否则按女仆姿态衰减系数同步缩放。
                // Non-zero manual ManBodyOffset (including per-scene overrides) takes precedence;
                // outside EditMode, when paired with a maid, do not lift the man if the maid herself
                // is not lifted (e.g. shoes hidden or highheeloffsetoff), otherwise scale by her stance.
                var effectiveOffset = manualOffset;
                if (!plugin.EditMode && partnerEntry != null)
                {
                    if (partnerEntry.Lift == 0f)
                        return;

                    effectiveOffset *= ComputeMaidStanceFactor(partnerEntry.Maid);
                }

                if (effectiveOffset != 0f)
                    actor.Apply(partnerEntry != null ? partnerEntry.Maid : actor.Character, effectiveOffset);
            }
            else if (partnerEntry != null && partnerEntry.Lift != 0f)
            {
                // 手动值为 0 时，自动同步配对女仆本帧的实际抬升高度
                // When manual offset is 0, auto-sync to the paired maid's actual lift this frame
                actor.Apply(partnerEntry.Maid, partnerEntry.Lift);
            }
        }
    }
}
