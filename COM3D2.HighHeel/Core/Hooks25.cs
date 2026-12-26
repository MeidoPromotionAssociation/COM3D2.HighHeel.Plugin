#if COM3D25_UNITY_2022
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace COM3D2.Highheel.Plugin.Core
{
    /// <summary>
    /// COM3D2.5 走官方 _heel：鞋子被标记成高跟鞋后，官方在 IK 阶段用固定的 25° 摆脚，
    /// 并在 Maid.OffsetUpdate 里加一点固定离地。插件只补「配置角度 − 25°」的差值，
    /// 另外接管脚趾造型和按配置/场景的精确离地。
    ///
    /// COM3D2.5 has native _heel support: the game rotates the foot by a fixed 25° during the
    /// IK pass and adds a small fixed ground offset. The plugin only tops up the difference to
    /// the configured angle, and takes over the toe posing and the exact ground clearance.
    /// </summary>
    public static class Hooks25
    {
        /// <summary>官方写死的脚部角度，见 HandFootIKCtrl.HIGHHEEL_ANGLE。</summary>
        private const float OfficialFootAngle = 25f;

        private const float MinimumFootAngle = 270f;

        private sealed class FootState
        {
            /// <summary>有配置，且官方这一帧确实会转脚 —— 两个条件都满足才由插件接手。</summary>
            public bool ShouldApply;

            public bool HasToeSnapshot;
            public float Z;
            public Vector3[] Toes;
        }

        private static readonly Dictionary<HandFootIKCtrl, FootState> FootStates = new();
        private static readonly Dictionary<Maid, bool> SavedHighHeelOffsetOn = new();
        private static readonly Dictionary<Maid, float> PendingMaidLifts = new();

        internal static bool GetOriginalHighHeelOffsetOn(Maid maid)
        {
            if (maid == null)
                return false;

            return SavedHighHeelOffsetOn.TryGetValue(maid, out var original)
                ? original
                : maid.isHighHeelOffsetOn;
        }

        internal static void ForgetMaid(Maid maid)
        {
            if (maid == null)
                return;

            SavedHighHeelOffsetOn.Remove(maid);
            PendingMaidLifts.Remove(maid);
        }

        internal static void Reset()
        {
            SavedHighHeelOffsetOn.Clear();
            PendingMaidLifts.Clear();
            FootStates.Clear();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(TBodySkin), nameof(TBodySkin.Load),
            typeof(MPN), typeof(Transform), typeof(Transform), typeof(Dictionary<string, Transform>),
            typeof(string), typeof(string), typeof(string), typeof(string),
            typeof(int), typeof(string), typeof(int), typeof(bool),
            typeof(int), typeof(bool), typeof(TBodySkin.SplitParam), typeof(TBodySkin.TargetBodyType),
            typeof(int))]
        public static void OnTBodySkinLoad(TBodySkin __instance)
        {
            Hooks.HandleShoeLoaded(__instance);

            if (Plugin.Instance == null || __instance.body == null)
                return;

            // 只有认出了 hhmod_ 配置的鞋子才强制标成高跟鞋，其余保持游戏自己的判断
            // Only shoes we recognised get forced to hiheel, everything else keeps the game's verdict
            if (__instance.SlotId == TBody.SlotID.shoes && Hooks.ShoeConfigs.ContainsKey(__instance.body))
                __instance.m_isHiheel = true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(HandFootIKCtrl), "SetHighHeelAngle")]
        public static void BeforeSetHighHeelAngle(HandFootIKCtrl __instance)
        {
            if (Plugin.Instance == null)
                return;

            if (!FootStates.TryGetValue(__instance, out var state))
            {
                state = new FootState();
                FootStates[__instance] = state;
            }

            state.ShouldApply = false;
            state.HasToeSnapshot = false;

            var body = __instance.myIKMgr != null ? __instance.myIKMgr.body : null;
            if (body == null)
                return;

            if (__instance.bone == null)
                return;

            var config = Plugin.Instance.Configuration.Enabled.Value ? Hooks.GetActiveConfig(body) : null;
            state.ShouldApply = config != null;
            if (!state.ShouldApply)
                return;

            // 官方在 IsHiheel 为假、或 isSetHighAngle 为假（拍照 / 姿势编辑）时会直接返回。
            // 那种场合是游戏故意不转脚，我们也跟着跳过，不去抢骨骼。
            // The official code bails out when IsHiheel is false or isSetHighAngle is false
            // (photo mode, pose editing). That is deliberate, so we skip as well.
            if (!body.IsHiheel || !__instance.isSetHighAngle)
            {
                state.ShouldApply = false;
                return;
            }

            state.Z = __instance.bone.localEulerAngles.z;

            // 官方会把脚趾改成「IK 初始化时抓的快照 − 25°」。ToeControl 为 0 时要还原成动画
            // 当前的姿态，所以先抓一份；抓不到就退化成让官方改。
            // The official code overwrites the toes with (snapshot - 25°). With ToeControl == 0 we
            // put the animation's own pose back, so capture it first.
            if (config.ToeControl == 0f && Hooks.MaidTransforms.TryGetValue(body, out var transforms))
            {
                var toes = __instance.isLeft ? transforms.ToesL : transforms.ToesR;
                state.Toes ??= new Vector3[6];
                for (var i = 0; i < 6; i++)
                {
                    if (toes[i] != null)
                        state.Toes[i] = toes[i].localEulerAngles;
                }
                state.HasToeSnapshot = true;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(HandFootIKCtrl), "SetHighHeelAngle")]
        public static void AfterSetHighHeelAngle(HandFootIKCtrl __instance)
        {
            if (!FootStates.TryGetValue(__instance, out var state) || !state.ShouldApply)
                return;

            var body = __instance.myIKMgr != null ? __instance.myIKMgr.body : null;
            if (body == null)
                return;
            var config = Hooks.GetActiveConfig(body);
            if (config == null)
                return;

            var left = __instance.isLeft;
            var foot = __instance.bone;
            if (foot == null)
            {
                state.ShouldApply = false;
                return;
            }
            var euler = foot.localEulerAngles;

            // 走到这里说明官方这一帧确实转了，applied 就是它加的角度（最多 25°）
            // Reaching this point means the official code did rotate, so applied is its angle
            var applied = Mathf.DeltaAngle(state.Z, euler.z);
            var target = left ? config.FootLAngle : config.FootRAngle;
            var max = left ? config.FootLMax : config.FootRMax;

            // 官方已经转了 25°（乘过姿态系数），只补到配置角度的差额
            // The official 25° (already weighted by foot orientation) is in place, top up the rest
            euler.z = Utility.ClampAngle(state.Z + applied + (target - OfficialFootAngle),
                MinimumFootAngle, max);
            foot.localEulerAngles = euler;

            if (!Hooks.MaidTransforms.TryGetValue(body, out var toeTransforms))
                return;

            if (config.ToeControl != 0f)
            {
                Hooks.RotateToesIndividual(left ? toeTransforms.ToesL : toeTransforms.ToesR,
                    Hooks.GetIndividualAngles(config, left ? "L" : "R"), left);
            }
            else if (state.HasToeSnapshot)
            {
                var toes = left ? toeTransforms.ToesL : toeTransforms.ToesR;
                for (var i = 0; i < 6; i++)
                {
                    if (toes[i] != null)
                        toes[i].localEulerAngles = state.Toes[i];
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Maid), "OffsetUpdate")]
        public static void BeforeOffsetUpdate(Maid __instance)
        {
            if (__instance == null)
                return;

            if (__instance.boMAN)
            {
                ManOffsetSync.BeforeManOffset(__instance);
                return;
            }

            // 仅在旧素体且 boOffsetY == false（原版不会覆写 m_goOffset）时撤销上次写入，
            // 其余情况直接清跟踪状态，避免在原版 SetPosOffsetDirect 前无谓标 Dirty 触发多余骨骼树重算。
            // Only revert localPosition when the official OffsetUpdate will not overwrite it;
            // otherwise clear tracking without dirtying the bone hierarchy.
            ManOffsetSync.PrepareMaidOffsetUpdate25(__instance);

            if (!SavedHighHeelOffsetOn.TryGetValue(__instance, out var originalHighHeelOffsetOn))
            {
                originalHighHeelOffsetOn = __instance.isHighHeelOffsetOn;
                SavedHighHeelOffsetOn[__instance] = originalHighHeelOffsetOn;
            }

            if (Plugin.Instance == null || !Plugin.Instance.Configuration.Enabled.Value || __instance.body0 == null)
            {
                PendingMaidLifts.Remove(__instance);
                return;
            }

            // 有 hhmod 配置时在 OffsetUpdate 前计算离地高度，同时临时关闭官方补偿。
            // Compute this maid's lift during her own OffsetUpdate and suppress the official offset.
            var config = Hooks.GetActiveConfig(__instance.body0);
            if (config != null)
            {
                var lift = ManOffsetSync.ComputeMaidLift(__instance, originalHighHeelOffsetOn, config);
                PendingMaidLifts[__instance] = lift;
                __instance.isHighHeelOffsetOn = false;
            }
            else
            {
                PendingMaidLifts.Remove(__instance);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Maid), "OffsetUpdate")]
        public static void AfterOffsetUpdate(Maid __instance)
        {
            if (__instance == null)
                return;

            if (__instance.boMAN)
            {
                ManOffsetSync.AfterManOffset(__instance);
                return;
            }

            if (SavedHighHeelOffsetOn.TryGetValue(__instance, out var saved))
            {
                __instance.isHighHeelOffsetOn = saved;
                SavedHighHeelOffsetOn.Remove(__instance);
            }

            var hasPendingLift = PendingMaidLifts.TryGetValue(__instance, out var lift);
            if (hasPendingLift)
                PendingMaidLifts.Remove(__instance);

            if (Plugin.Instance == null)
                return;

            // Clear the cached lift as well as the transform when the plugin is disabled.
            ManOffsetSync.ApplyMaidOffset25(__instance,
                hasPendingLift && Plugin.Instance.Configuration.Enabled.Value ? lift : 0f);
        }
    }
}
#endif
