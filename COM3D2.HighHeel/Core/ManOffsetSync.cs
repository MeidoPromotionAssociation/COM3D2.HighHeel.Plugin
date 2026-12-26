using System;
using System.Collections.Generic;
using UnityEngine;

namespace COM3D2.Highheel.Plugin.Core
{
    /// <summary>
    /// 负责两件事：
    /// 1. 结合官方骨骼朝向点积与按自身腿长归一化的骨盆-脚高差，计算女仆的姿态衰减系数，避免坐/跪/躺时浮空；
    /// 2. 合并脚本、位置和身体 IK 关联，每名男性跟随关联女仆中实际抬升最高的一位。
    ///    非零 ManBodyOffset 优先使用手动值；为 0 时读取配对女仆当前的抬升。
    ///
    /// Handles two things:
    /// 1. Scales a maid's body offset using the official bone-orientation dot product combined with a
    ///    leg-length-normalized pelvis-to-foot check so sitting/kneeling/lying poses do not float;
    /// 2. Combines script, position and body IK links and follows the largest lift for each man.
    ///    A non-zero manual ManBodyOffset takes precedence; 0 uses the paired maid's current lift.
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

        private readonly struct PartnerLink
        {
            public readonly MotionKagManager Slot;
            public readonly Maid Partner;

            public PartnerLink(MotionKagManager slot, Maid partner)
            {
                Slot = slot;
                Partner = partner;
            }
        }

        private sealed class ManActor
        {
            public Maid Character;
            public Maid Owner;
            public readonly List<PartnerLink> Links = new();
#if COM3D25_UNITY_2022
            public readonly List<Maid> ReverseTargets = new();
            public Maid DirectTarget;
            public int LastUpdateFrame = -1;
#endif

            private ReversibleOffset appliedOffset;

            public void Apply(Maid source, float y)
            {
                Owner = appliedOffset.Apply(Character, y) ? source : null;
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
            }

            public void RemoveSlot(MotionKagManager slot)
            {
                for (var i = Links.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(Links[i].Slot, slot))
                        continue;
                    if (ReferenceEquals(Links[i].Partner, Owner))
                        Restore();
                    Links.RemoveAt(i);
                }
            }

            public void ForgetMaid(Maid maid)
            {
                if (ReferenceEquals(Owner, maid))
                    Restore();
                for (var i = Links.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(Links[i].Partner, maid))
                        Links.RemoveAt(i);
#if COM3D25_UNITY_2022
                ReverseTargets.Remove(maid);
                if (ReferenceEquals(DirectTarget, maid))
                    DirectTarget = null;
#endif
            }

#if COM3D25_UNITY_2022
            public bool IsLinked(Maid maid)
            {
                if (ReferenceEquals(DirectTarget, maid) || ReverseTargets.Contains(maid))
                    return true;
                for (var i = 0; i < Links.Count; i++)
                    if (ReferenceEquals(Links[i].Partner, maid))
                        return true;
                return false;
            }
#endif
        }

        private static readonly Dictionary<Maid, ManActor> ManActors = new();
#if COM3D25_UNITY_2022
        private static int reverseFrame = -1;
        private static readonly Dictionary<Maid, ReversibleOffset> MaidOffsets25 = new();
        private static readonly Dictionary<Maid, float> MaidLifts25 = new();
#endif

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

            var upperUp = Mathf.Clamp01(Mathf.Max(-pelvis.right.y, Mathf.Max(thighL.right.y, thighR.right.y)));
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

        internal static void Reset()
        {
            foreach (var actor in ManActors.Values)
                actor.Restore();
            ManActors.Clear();
#if COM3D25_UNITY_2022
            reverseFrame = -1;
            foreach (var offset in MaidOffsets25.Values)
                offset.Suspend();
            MaidOffsets25.Clear();
            MaidLifts25.Clear();
            Hooks25.Reset();
#else
            HighHeelBodyOffset.Clean();
#endif
        }

        internal static void OnShoeChanged(TBody body)
        {
            if (!body)
                return;

            var character = body.maid;
            if (character)
            {
                foreach (var actor in ManActors.Values)
                    if (ReferenceEquals(actor.Character, character) || ReferenceEquals(actor.Owner, character))
                        actor.Restore();
            }

#if COM3D25_UNITY_2022
            if (body.maid)
            {
                RestoreMaidOffset25(body.maid);
                MaidLifts25.Remove(body.maid);
            }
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

            if (ManActors.TryGetValue(who, out var ownActor))
            {
                ownActor.Restore();
                ManActors.Remove(who);
            }

            foreach (var actor in ManActors.Values)
                actor.ForgetMaid(who);

#if COM3D25_UNITY_2022
            RestoreMaidOffset25(who);
            MaidOffsets25.Remove(who);
            MaidLifts25.Remove(who);
            Hooks25.ForgetMaid(who);
#else
            if (who && who.body0)
                HighHeelBodyOffset.SetBodyOffset(who.body0, 0f);
#endif
        }

        internal static void Deactivate(CharacterMgr mgr, int index, bool isMan)
        {
            if (mgr == null || index < 0)
                return;

            var limit = isMan ? mgr.GetManCount() : mgr.GetMaidCount();
            if (index < limit)
                Forget(isMan ? mgr.GetMan(index) : mgr.GetMaid(index));
        }

        internal static void Bind(Maid man, Maid woman, MotionKagManager slot = null)
        {
            if (!man || !man.boMAN)
                return;

            var actor = GetOrCreateActor(man);
            if (!woman || woman.boMAN)
            {
                actor.RemoveSlot(slot);
                return;
            }
            var links = actor.Links;
            for (var i = 0; i < links.Count; i++)
                if (ReferenceEquals(links[i].Slot, slot) && ReferenceEquals(links[i].Partner, woman))
                    return;
            links.Add(new PartnerLink(slot, woman));
        }

        // A slot may replace either character during LoadScriptFile. Never detach other slots
        // belonging to the same man, or other men sharing this maid.
        internal static void RefreshSlot(MotionKagManager slot)
        {
            foreach (var actor in ManActors.Values)
                actor.RemoveSlot(slot);
            if (slot.main_maid && !slot.main_maid.boMAN)
                Bind(slot.main_man, slot.main_maid, slot);
        }

        private static ManActor GetOrCreateActor(Maid man)
        {
            if (!ManActors.TryGetValue(man, out var actor))
            {
                actor = new ManActor { Character = man };
                ManActors.Add(man, actor);
            }
            return actor;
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
        /// 2.5 女仆 OffsetUpdate 后在局部空间施加可逆抬升，并同步更新同一帧里配对到她的男主。
        /// Applies a reversible local-space lift after OffsetUpdate and keeps any paired man in sync
        /// within the same frame.
        /// </summary>
        internal static void ApplyMaidOffset25(Maid maid, float lift)
        {
            if (!maid || maid.boMAN)
                return;

            var previous = GetMaidLift(maid);
            if (lift == 0f)
            {
                RestoreMaidOffset25(maid);
                MaidLifts25.Remove(maid);
            }
            else
            {
                MaidOffsets25.TryGetValue(maid, out var applied);
                if (applied.Apply(maid, lift))
                {
                    MaidOffsets25[maid] = applied;
                    MaidLifts25[maid] = lift;
                }
                else
                {
                    MaidOffsets25.Remove(maid);
                    MaidLifts25.Remove(maid);
                    lift = 0f;
                }
            }

            // Maid.Update and TBody.LateUpdate can run in either character order.
            // Re-evaluate an already updated man when any contender's lift changes.
            if (previous == lift || !PluginConfig.UseManOffset.Value)
                return;

            var frame = Time.frameCount;
            foreach (var actor in ManActors.Values)
            {
                if (actor.LastUpdateFrame == frame && actor.IsLinked(maid))
                    UpdateManOffset(actor.Character);
            }
        }

        private static void RestoreMaidOffset25(Maid maid)
        {
            if (maid == null || !MaidOffsets25.TryGetValue(maid, out var applied))
                return;

            applied.Suspend();
            // Once the reversible offset has been removed there is no state left to
            // preserve. Keeping an empty entry made the dictionary retain every maid
            // that had ever worn an hhmod shoe.
            MaidOffsets25.Remove(maid);
        }

        private static Maid GetBodyIKTarget(Maid character)
        {
            var body = character.body0;
            if (!body || !body.isLoadedBody)
                return null;

            var ik = body.fullBodyIK;
            if (ik == null || ik.bodyOffsetCtrl == null)
                return null;

            var point = ik.bodyOffsetCtrl.pointIKData;
            return point != null && point.isIKExecNotWeight0
                ? point.curTargetData?.targetChara : null;
        }

        // Build the reverse index once per frame, reusing each man's list. A maid may
        // target one man while also being targeted by any number of other men.
        private static void RefreshReverseTargets(int frame)
        {
            if (reverseFrame == frame)
                return;

            reverseFrame = frame;
            foreach (var actor in ManActors.Values)
                actor.ReverseTargets.Clear();

            var mgr = GameMain.Instance?.CharacterMgr;
            if (mgr == null)
                return;

            var count = mgr.GetMaidCount();
            for (var i = 0; i < count; i++)
            {
                var maid = mgr.GetMaid(i);
                if (!maid || maid.boMAN || !maid.Visible)
                    continue;

                var man = GetBodyIKTarget(maid);
                if (man && man.boMAN)
                    GetOrCreateActor(man).ReverseTargets.Add(maid);
            }
        }

        internal static void BeforeManOffset(Maid man)
        {
            if (!man || !man.boMAN || !ManActors.TryGetValue(man, out var actor) || !actor.Owner)
                return;

            if (WillGameOverwriteOffset25(man))
                actor.ClearTracking();
            else
                actor.Suspend();
        }

        internal static void AfterManOffset(Maid man)
        {
            UpdateManOffset(man);
        }
#endif

        internal static float GetMaidLift(Maid maid)
        {
#if COM3D25_UNITY_2022
            return maid && MaidLifts25.TryGetValue(maid, out var lift) ? lift : 0f;
#else
            return maid && maid.body0 ? HighHeelBodyOffset.GetBodyOffset(maid.body0) : 0f;
#endif
        }

        internal static bool IsManual(float value)
        {
            return value != 0f && !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void Consider(Maid maid, ref Maid best, ref float bestLift)
        {
            if (!maid || maid.boMAN || !maid.Visible || !maid.body0 || !maid.body0.isLoadedBody)
                return;

            var lift = GetMaidLift(maid);
            if (!best || lift > bestLift)
            {
                best = maid;
                bestLift = lift;
            }
        }

        private static Maid HighestPartner(ManActor actor, out float lift)
        {
            Maid best = null;
            lift = 0f;
#if COM3D25_UNITY_2022
            var frame = Time.frameCount;
            RefreshReverseTargets(frame);
            actor.LastUpdateFrame = frame;
            actor.DirectTarget = GetBodyIKTarget(actor.Character);
            Consider(actor.DirectTarget, ref best, ref lift);
            for (var i = 0; i < actor.ReverseTargets.Count; i++)
                Consider(actor.ReverseTargets[i], ref best, ref lift);
#endif
            for (var i = 0; i < actor.Links.Count; i++)
            {
                var link = actor.Links[i];
                if (link.Slot == null || link.Slot.enabled)
                    Consider(link.Partner, ref best, ref lift);
            }
            return best;
        }

        internal static void UpdateManOffset(Maid man)
        {
            if (!man || !man.boMAN)
                return;

            var plugin = Plugin.Instance;
            if (!plugin || plugin.Configuration == null || !plugin.Configuration.Enabled.Value ||
                !PluginConfig.UseManOffset.Value || !man.Visible || !man.body0 || !man.body0.isLoadedBody)
            {
                if (ManActors.TryGetValue(man, out var existingActor))
                    existingActor.Restore();
                return;
            }

            var actor = GetOrCreateActor(man);

            try
            {
                var partner = HighestPartner(actor, out var maidLift);
                var manualOffset = plugin.BodyOffsets.GetManBodyOffsetForScene(
                    Hooks.currentSceneName ?? string.Empty,
                    PluginConfig.EnableGlobalPreSceneOffsetSettings.Value,
                    partner ? partner.body0 : null);
                var lift = maidLift;
                if (IsManual(manualOffset))
                {
                    lift = manualOffset;
                    if (!plugin.EditMode && partner)
                        lift = maidLift == 0f ? 0f : manualOffset * ComputeMaidStanceFactor(partner);
                }

                if (lift == 0f)
                    actor.Restore();
                else
                    actor.Apply(partner ? partner : man, lift);
            }
            catch (Exception ex)
            {
                actor.Restore();
                if (!warned)
                {
                    warned = true;
                    plugin.Logger.LogWarning($"HighHeel man offset update skipped: {ex}");
                }
            }
        }
    }
}
