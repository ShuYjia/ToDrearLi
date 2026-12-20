using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Bpf.Editor
{
    /// <summary>
    /// Android / PICO 批处理构建入口。
    ///
    /// 用途：批工程（junction 共享 Assets/Packages/ProjectSettings）命令行构建，
    /// 例如：
    ///   Unity.exe -batchmode -projectPath "D:\gitea_obj\_unity projection\gitea_BPF__batchbuild"
    ///     -executeMethod Bpf.Editor.BpfBatchBuild.BuildAndroidDevelopment
    ///     -logFile "&lt;批工程&gt;\Logs\build.log"
    ///
    /// 约定（AGENTS.md）：Android/PICO 导出默认在批工程做，主工程保持打开供
    /// Unity MCP 使用；产物落在工程根的 Builds/（批工程里是本地目录）。
    ///
    /// 两个入口都在菜单 BPF/Build 下，主工程里也可以手动点（会切换主工程
    /// 构建目标，一般不要在主工程用）。
    /// </summary>
    public static class BpfBatchBuild
    {
        private const string OutputFolder = "Builds";

        [MenuItem("BPF/Build/Android Development APK")]
        public static void BuildAndroidDevelopment()
        {
            BuildAndroid(development: true);
        }

        [MenuItem("BPF/Build/Android Release APK")]
        public static void BuildAndroidRelease()
        {
            BuildAndroid(development: false);
        }

        private static void BuildAndroid(bool development)
        {
            if (!EnsureAndroidTarget())
            {
                Finish(1);
                return;
            }

            AssertPlayerSettings();
            ConfigureSigning();

            // 构建窗口的持久化开关也要对齐，避免批工程 Library 里残留旧值
            EditorUserBuildSettings.development = development;
            EditorUserBuildSettings.allowDebugging = development;
            EditorUserBuildSettings.connectProfiler = false;
            EditorUserBuildSettings.exportAsGoogleAndroidProject = false;
            EditorUserBuildSettings.buildAppBundle = false;

            string[] scenes = EditorBuildSettings.scenes
                .Where(scene => scene.enabled)
                .Select(scene => scene.path)
                .ToArray();

            if (scenes.Length == 0)
            {
                Debug.LogError("[BpfBatchBuild] 没有启用的场景，检查 ProjectSettings/EditorBuildSettings.asset");
                Finish(1);
                return;
            }

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string outputDir = Path.Combine(projectRoot, OutputFolder);
            Directory.CreateDirectory(outputDir);

            string fileName = "gitea_BPF_" + (development ? "dev" : "release")
                + "_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".apk";
            string outputPath = Path.Combine(outputDir, fileName);

            BuildOptions options = development
                ? BuildOptions.Development | BuildOptions.AllowDebugging
                : BuildOptions.None;

            BuildPlayerOptions playerOptions = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = outputPath,
                target = BuildTarget.Android,
                targetGroup = BuildTargetGroup.Android,
                options = options,
            };

            Debug.Log("[BpfBatchBuild] 开始构建：" + fileName
                + " 场景=" + scenes.Length
                + " development=" + development
                + " arch=" + PlayerSettings.Android.targetArchitectures
                + " backend=" + PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android)
                + " bundle=" + PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android)
                + " versionCode=" + PlayerSettings.Android.bundleVersionCode);

            BuildReport report = BuildPipeline.BuildPlayer(playerOptions);
            BuildSummary summary = report.summary;

            Debug.Log("[BpfBatchBuild] 构建结束：" + summary.result
                + " 大小=" + (summary.totalSize / 1024f / 1024f).ToString("F1") + "MB"
                + " 耗时=" + summary.totalTime
                + " errors=" + summary.totalErrors
                + " warnings=" + summary.totalWarnings
                + " 输出=" + outputPath);

            Finish(summary.result == BuildResult.Succeeded ? 0 : 1);
        }

        /// <summary>批工程首次打开时 ActiveTarget 是本机平台，必须切到 Android。</summary>
        private static bool EnsureAndroidTarget()
        {
            if (EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android)
            {
                return true;
            }

            Debug.Log("[BpfBatchBuild] 切换构建目标到 Android（首次在批工程构建时较慢）");
            bool switched = EditorUserBuildSettings.SwitchActiveBuildTarget(
                BuildTargetGroup.Android, BuildTarget.Android);
            Debug.Log("[BpfBatchBuild] 切换结果：" + switched
                + " 当前=" + EditorUserBuildSettings.activeBuildTarget);
            return switched;
        }

        /// <summary>PICO 必须 ARM64 + IL2CPP；不满足就明确报错而不是悄悄出错包。</summary>
        private static void AssertPlayerSettings()
        {
            if (PlayerSettings.Android.targetArchitectures != AndroidArchitecture.ARM64)
            {
                Debug.LogWarning("[BpfBatchBuild] targetArchitectures 不是纯 ARM64，当前="
                    + PlayerSettings.Android.targetArchitectures + "（PICO 需要 ARM64）");
            }

            if (PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android) != ScriptingImplementation.IL2CPP)
            {
                Debug.LogError("[BpfBatchBuild] Android 脚本后端不是 IL2CPP，ARM64 无法构建");
            }
        }

        /// <summary>
        /// 签名配置。工程里原先配的自定义 keystore 指向
        /// C:/Users/admin/... （本机不存在）且密码不会随工程保存，
        /// 批处理没有弹窗可输——不处理会直接构建失败：
        ///   UnityException: Can not sign the application
        ///
        /// 规则：有 BPF_KEYSTORE_PASS + BPF_KEYALIAS_PASS 环境变量且 keystore
        /// 文件存在 → 用自定义 keystore；否则回退 debug keystore（内测够用，
        /// 但与旧签名的包不能互相覆盖安装，需先 adb uninstall）。
        /// </summary>
        private static void ConfigureSigning()
        {
            string keystorePath = PlayerSettings.Android.keystoreName;
            string keystorePass = Environment.GetEnvironmentVariable("BPF_KEYSTORE_PASS");
            string keyaliasPass = Environment.GetEnvironmentVariable("BPF_KEYALIAS_PASS");

            bool keystoreExists = !string.IsNullOrEmpty(keystorePath) && File.Exists(keystorePath);
            bool hasPasswords = !string.IsNullOrEmpty(keystorePass) && !string.IsNullOrEmpty(keyaliasPass);

            if (keystoreExists && hasPasswords)
            {
                PlayerSettings.Android.useCustomKeystore = true;
                PlayerSettings.keystorePass = keystorePass;
                PlayerSettings.keyaliasPass = keyaliasPass;
                Debug.Log("[BpfBatchBuild] 签名：自定义 keystore " + keystorePath
                    + " alias=" + PlayerSettings.Android.keyaliasName);
                return;
            }

            PlayerSettings.Android.useCustomKeystore = false;
            Debug.LogWarning("[BpfBatchBuild] 签名：回退 debug keystore"
                + "（自定义 keystore=" + (keystorePath ?? "<空>")
                + " 存在=" + keystoreExists
                + " 密码=" + (hasPasswords ? "有" : "无")
                + "）。发布包请设置 BPF_KEYSTORE_PASS/BPF_KEYALIAS_PASS 环境变量。");
        }

        private static void Finish(int exitCode)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(exitCode);
            }
        }
    }
}
