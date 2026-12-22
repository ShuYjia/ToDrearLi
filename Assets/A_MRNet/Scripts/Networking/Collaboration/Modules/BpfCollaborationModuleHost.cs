using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>运行时标记：模块适配器宿主已创建，避免重复挂载。</summary>
    public sealed class BpfCollaborationModuleHost : MonoBehaviour
    {
    }

    /// <summary>
    /// 不修改场景 YAML 的模块适配器安装入口：场景加载后自动创建宿主对象
    /// （DontDestroyOnLoad），为 M02、M05–M11 各挂一个协作适配器。
    /// </summary>
    public static class BpfCollaborationModuleInstaller
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void EnsureInstalled()
        {
            if (Object.FindObjectOfType<BpfCollaborationModuleHost>() != null)
            {
                return;
            }

            GameObject host = new GameObject("BpfCollaborationModules");
            Object.DontDestroyOnLoad(host);
            host.AddComponent<BpfCollaborationModuleHost>();
            host.AddComponent<BpfM02CollaborationSync>();
            host.AddComponent<BpfM05CollaborationSync>();
            BpfRackAssemblyCollaborationSync m06 = host.AddComponent<BpfRackAssemblyCollaborationSync>();
            m06.Configure(BpfCollaborationScope.M06, "M06");
            BpfRackAssemblyCollaborationSync m07 = host.AddComponent<BpfRackAssemblyCollaborationSync>();
            m07.Configure(BpfCollaborationScope.M07, "M07");
            host.AddComponent<BpfM08CollaborationSync>();
            host.AddComponent<BpfM09CollaborationSync>();
            host.AddComponent<BpfM10CollaborationSync>();
            host.AddComponent<BpfM11CollaborationSync>();
        }
    }
}
