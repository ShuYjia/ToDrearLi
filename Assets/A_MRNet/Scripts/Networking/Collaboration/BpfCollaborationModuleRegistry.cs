using System;
using System.Collections.Generic;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 协作模块适配器注册表。适配器在自身 Awake/OnEnable 时运行期注册，
    /// 不修改场景 YAML，也兼容测试副本与晚加载对象。
    /// </summary>
    public static class BpfCollaborationModuleRegistry
    {
        private static readonly List<IBpfCollaborativeModule> Modules =
            new List<IBpfCollaborativeModule>();

        public static IReadOnlyList<IBpfCollaborativeModule> All => Modules;

        public static void Register(IBpfCollaborativeModule module)
        {
            if (module == null)
            {
                return;
            }

            int existing = IndexOf(module.ModuleKey, module.NodeName);
            if (existing >= 0)
            {
                Modules[existing] = module;
                return;
            }

            Modules.Add(module);
        }

        public static void Unregister(IBpfCollaborativeModule module)
        {
            if (module == null)
            {
                return;
            }

            int index = IndexOf(module.ModuleKey, module.NodeName);
            if (index >= 0)
            {
                Modules.RemoveAt(index);
            }
        }

        public static IBpfCollaborativeModule Find(string nodeName, string moduleKey)
        {
            if (string.IsNullOrEmpty(moduleKey))
            {
                return null;
            }

            for (int i = 0; i < Modules.Count; i++)
            {
                IBpfCollaborativeModule module = Modules[i];
                if (module != null &&
                    string.Equals(module.ModuleKey, moduleKey, StringComparison.Ordinal) &&
                    (string.IsNullOrEmpty(nodeName) ||
                     string.Equals(module.NodeName, nodeName, StringComparison.Ordinal)))
                {
                    return module;
                }
            }

            // 同一 ModuleKey 可能跨节点（例如 06/07 共用装配控制器），按 Key 回退。
            if (!string.IsNullOrEmpty(nodeName))
            {
                for (int i = 0; i < Modules.Count; i++)
                {
                    IBpfCollaborativeModule module = Modules[i];
                    if (module != null &&
                        string.Equals(module.ModuleKey, moduleKey, StringComparison.Ordinal))
                    {
                        return module;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 从 actionKey 中解析模块键：约定格式为 `ModuleKey|command[|arg...]`。
        /// 若 actionKey 本身即为已注册模块键也直接命中。
        /// </summary>
        public static IBpfCollaborativeModule FindByActionKey(string nodeName, string actionKey)
        {
            if (string.IsNullOrEmpty(actionKey))
            {
                return null;
            }

            IBpfCollaborativeModule direct = Find(nodeName, actionKey);
            if (direct != null)
            {
                return direct;
            }

            int separator = actionKey.IndexOf('|');
            if (separator > 0)
            {
                string moduleKey = actionKey.Substring(0, separator);
                return Find(nodeName, moduleKey);
            }

            return null;
        }

        public static int CountForNode(string nodeName)
        {
            int count = 0;
            for (int i = 0; i < Modules.Count; i++)
            {
                if (Modules[i] != null &&
                    string.Equals(Modules[i].NodeName, nodeName, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            return count;
        }

        public static List<IBpfCollaborativeModule> Snapshot()
        {
            return new List<IBpfCollaborativeModule>(Modules);
        }

        public static void ResetAll()
        {
            // 只通知模块还原状态，不移除注册（适配器 OnEnable 不会在下一次进房重跑）。
            IBpfCollaborativeModule[] copy = Modules.ToArray();
            for (int i = 0; i < copy.Length; i++)
            {
                try
                {
                    copy[i]?.OnRoomReset();
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[Bpf|Collab] module reset failed: " + e.Message);
                }
            }
        }

        /// <summary>
        /// 按父链识别组件所属节点：优先 NodePanelBase.datas.name，
        /// 再匹配 TexCore_XXSteps / 节点名容器。用于区分 M10/M11 复用的工作流实例。
        /// </summary>
        public static string ResolveOwnerNodeName(Component component)
        {
            if (component == null)
            {
                return string.Empty;
            }

            for (Transform current = component.transform; current != null; current = current.parent)
            {
                NodePanelBase panel = current.GetComponent<NodePanelBase>();
                if (panel != null && panel.datas != null && !string.IsNullOrEmpty(panel.datas.name))
                {
                    return panel.datas.name;
                }

                string containerName = current.name ?? string.Empty;
                if (containerName == "TexCore_11Steps") return BpfCollaborationScope.M11;
                if (containerName == "TexCore_10Steps") return BpfCollaborationScope.M10;
                if (containerName == "TexCore_09Steps") return BpfCollaborationScope.M09;
                if (containerName == "TexCore_08Steps") return BpfCollaborationScope.M08;
                if (containerName == "TexCore_07Steps") return BpfCollaborationScope.M07;
                if (containerName == "TexCore_06Steps") return BpfCollaborationScope.M06;
                if (containerName == "TexCore_05Steps") return BpfCollaborationScope.M05;
                if (containerName == "TexCore_02Steps") return BpfCollaborationScope.M02;
                if (string.Equals(containerName, BpfCollaborationScope.M02, StringComparison.Ordinal))
                    return BpfCollaborationScope.M02;
                if (string.Equals(containerName, BpfCollaborationScope.M05, StringComparison.Ordinal))
                    return BpfCollaborationScope.M05;
                if (string.Equals(containerName, BpfCollaborationScope.M06, StringComparison.Ordinal))
                    return BpfCollaborationScope.M06;
                if (string.Equals(containerName, BpfCollaborationScope.M07, StringComparison.Ordinal))
                    return BpfCollaborationScope.M07;
                if (string.Equals(containerName, BpfCollaborationScope.M08, StringComparison.Ordinal))
                    return BpfCollaborationScope.M08;
                if (string.Equals(containerName, BpfCollaborationScope.M09, StringComparison.Ordinal))
                    return BpfCollaborationScope.M09;
                if (string.Equals(containerName, BpfCollaborationScope.M10, StringComparison.Ordinal))
                    return BpfCollaborationScope.M10;
                if (string.Equals(containerName, BpfCollaborationScope.M11, StringComparison.Ordinal))
                    return BpfCollaborationScope.M11;
            }

            return string.Empty;
        }

        private static int IndexOf(string moduleKey, string nodeName)
        {
            for (int i = 0; i < Modules.Count; i++)
            {
                IBpfCollaborativeModule module = Modules[i];
                if (module != null &&
                    string.Equals(module.ModuleKey, moduleKey, StringComparison.Ordinal) &&
                    string.Equals(module.NodeName, nodeName, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
