using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.MR
{
    /// <summary>
    /// PICO 视频透视（VST）运行期开关。
    ///
    /// 透视要两段开关同时成立：
    ///   1. 构建期：PXR_ProjectSetting.videoSeeThrough = 1，
    ///      由 PXR_BuildProcessor 写入 AndroidManifest 的 enable_vst 元数据；
    ///   2. 运行期：PXR_Manager.EnableVideoSeeThrough = true，
    ///      其 setter 内部调用 UPxr_SetSeeThroughBackground 打开透视背景。
    ///
    /// 只用 RuntimeInitializeOnLoadMethod 会在首个场景后只执行一次，
    /// Host 切换业务场景时背景可能被重建，因此额外订阅 sceneLoaded 重放。
    /// 编辑器内不执行，避免没有 PXR 运行时时误调底层插件。
    /// </summary>
    public static class BpfPassthroughBootstrap
    {
        private const string LogTag = "Bpf|MR";

        private static bool installed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (installed)
            {
                return;
            }

            installed = true;
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            SceneManager.sceneLoaded += HandleSceneLoaded;
            Apply();
        }

        private static void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Apply();
        }

        private static void Apply()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // PXR_Manager 位于 Unity.XR.PXR 命名空间；这里用全限定名，
            // 避免在非 Android 平台的编译单元里引入 PICO 包依赖。
            // setter 带值相等检查，场景切换后若底层背景已被重置，
            // 必须先落回 false 才能再次触发 UPxr_SetSeeThroughBackground。
            Unity.XR.PXR.PXR_Manager.EnableVideoSeeThrough = false;
            Unity.XR.PXR.PXR_Manager.EnableVideoSeeThrough = true;
            Debug.Log("[" + LogTag + "] passthrough_enabled scene="
                + SceneManager.GetActiveScene().name);
#endif
        }
    }
}
