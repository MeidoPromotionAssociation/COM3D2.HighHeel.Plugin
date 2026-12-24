using System;
using System.Collections.Generic;

namespace COM3D2.Highheel.Plugin.Core
{
    public class BodyOffsetConfig
    {
        private readonly object _lock = new();

        public BodyOffsetConfig()
        {
            PerSceneBodyOffsets = new Dictionary<string, float>();
            PerSceneManBodyOffsets = new Dictionary<string, float>();
            DefaultBodyOffset = 0.04f;  // Experience-based values
            DefaultManBodyOffset = 0f;
        }

        public float DefaultBodyOffset { get; set; }
        public float DefaultManBodyOffset { get; set; }
        public Dictionary<string, float> PerSceneBodyOffsets { get; private set; }
        public Dictionary<string, float> PerSceneManBodyOffsets { get; private set; }

        public float GetBodyOffsetForScene(string currentSceneName, bool isGlobal, ShoeConfig config)
        {
            try
            {
                var scene = currentSceneName ?? string.Empty;

                // If in edit mode, use this value directly, since there is a GUI
                if (Plugin.Instance.EditMode)
                {
                    // 编辑模式下也让逐场景覆盖先生效，否则 UI 上调它看不到任何变化
                    // The per-scene override wins in edit mode too, otherwise tuning it in the
                    // GUI would show no effect at all
                    lock (_lock)
                    {
                        if (config?.PerSceneBodyOffsets != null &&
                            config.PerSceneBodyOffsets.TryGetValue(scene, out var sceneOffset))
                            return sceneOffset;
                    }
                    return config.BodyOffset;
                }

                if (isGlobal)
                {
                    lock (_lock)
                    {
                        if (PerSceneBodyOffsets != null && PerSceneBodyOffsets.TryGetValue(scene, out var offset))
                        {
                            return offset;
                        }
                        return DefaultBodyOffset;
                    }
                }
                else
                {
                    if (config == null)
                    {
                        Utility.LogWaringWithThrottle("ShoesConfig is null. Returning default body offset.");
                        return DefaultBodyOffset;
                    }
                    lock (_lock)
                    {
                        if (config.PerSceneBodyOffsets != null && config.PerSceneBodyOffsets.TryGetValue(scene, out var offset))
                        {
                            return offset;
                        }

                        return config.BodyOffset;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Instance.Logger.LogError($"Error in GetBodyOffsetForScene: {ex.Message}");
                return DefaultBodyOffset; // Return a safe default value
            }
        }

        public float GetManBodyOffsetForScene(string currentSceneName, bool isGlobal)
        {
            return GetManBodyOffsetForScene(currentSceneName, isGlobal, null);
        }

        public float GetManBodyOffsetForScene(string currentSceneName, bool isGlobal, TBody partnerBody)
        {
            try
            {
                var scene = currentSceneName ?? string.Empty;

                // If in edit mode, use this value directly, since there is a GUI
                if (Plugin.Instance.EditMode)
                {
                    // 同上：逐场景覆盖优先
                    // Same as above: the per-scene override wins
                    var editConfig = Plugin.Instance.EditModeConfig;
                    lock (_lock)
                    {
                        if (editConfig?.PerSceneManBodyOffsets != null &&
                            editConfig.PerSceneManBodyOffsets.TryGetValue(scene, out var sceneOffset))
                            return sceneOffset;
                    }
                    return editConfig.ManBodyOffset;
                }

                if (isGlobal)
                {
                    lock (_lock)
                    {
                        if (PerSceneManBodyOffsets != null &&
                            PerSceneManBodyOffsets.TryGetValue(scene, out var offset))
                            return offset;
                    }
                    return DefaultManBodyOffset;
                }
                else
                {
                    var targetBody = partnerBody;
                    if (targetBody == null)
                    {
                        var maid0 = GameMain.Instance?.CharacterMgr?.GetMaid(0);
                        targetBody = maid0 != null ? maid0.body0 : null;
                    }

                    if (targetBody == null || !targetBody.GetSlotVisible(TBody.SlotID.shoes))
                        return DefaultManBodyOffset;

                    var config = Hooks.GetConfig(targetBody);
                    if (config == null)
                        return DefaultManBodyOffset;

                    lock (_lock)
                    {
                        if (config.PerSceneManBodyOffsets != null &&
                            config.PerSceneManBodyOffsets.TryGetValue(scene, out var offset))
                        {
                            return offset;
                        }

                        return config.ManBodyOffset;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Instance.Logger.LogError($"Error in GetManBodyOffsetForScene: {ex.Message}");
                return DefaultManBodyOffset; // Return a safe default value
            }
        }

        public void SetBodyOffsetForScene(string currentSceneName, float offset)
        {
            try
            {
                lock (_lock)
                {
                    PerSceneBodyOffsets ??= new Dictionary<string, float>();
                    PerSceneBodyOffsets[currentSceneName] = offset;
                }
            }
            catch (Exception ex)
            {
               Plugin.Instance.Logger.LogError($"Error in SetBodyOffsetForScene: {ex.Message}");
            }
        }

        public void SetManBodyOffsetForScene(string currentSceneName, float offset)
        {
            try
            {
                lock (_lock)
                {
                    PerSceneManBodyOffsets ??= new Dictionary<string, float>();
                    PerSceneManBodyOffsets[currentSceneName] = offset;
                }
            }
            catch (Exception ex)
            {
               Plugin.Instance.Logger.LogError($"Error in SetManBodyOffsetForScene: {ex.Message}");
            }
        }
    }
}