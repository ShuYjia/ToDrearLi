using System;
using System.Collections.Generic;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// M06 货架安装 / M07 播种墙安装共用协作适配器（按节点各挂一个）。
    /// 负责步骤索引/激活态/已完成目标位同步与指令步骤确认；
    /// 动态部件召唤/放置仍由 BpfRackAssemblyNetwork 复用原控制器逻辑。
    /// </summary>
    // 同一宿主上分别挂载 M06 与 M07 两个实例，不能限制为单实例组件。
    public sealed class BpfRackAssemblyCollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        [SerializeField] private string nodeName = BpfCollaborationScope.M06;
        [SerializeField] private string moduleKey = "M06";

        public string ModuleKey => string.IsNullOrEmpty(moduleKey) ? DeriveModuleKey(nodeName) : moduleKey;
        public string NodeName => nodeName;

        public void Configure(string targetNode, string key)
        {
            nodeName = targetNode;
            moduleKey = string.IsNullOrEmpty(key) ? DeriveModuleKey(targetNode) : key;
        }

        private static string DeriveModuleKey(string targetNode)
        {
            return targetNode == BpfCollaborationScope.M07 ? "M07" : "M06";
        }

        private void OnEnable()
        {
            if (string.IsNullOrEmpty(moduleKey))
            {
                moduleKey = DeriveModuleKey(nodeName);
            }

            BpfCollaborationModuleRegistry.Register(this);
        }

        private void OnDisable()
        {
            BpfCollaborationModuleRegistry.Unregister(this);
        }

        public bool TryHandleAuthorityRequest(in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult execution)
        {
            string command = ExtractCommand(request.ActionKey);
            if (command != "ConfirmInstruction")
            {
                execution = default;
                return false;
            }

            TexCore_RackAssemblyController controller = FindController();
            if (controller == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("rack_controller_missing");
                return true;
            }

            RackAssemblyStepDefinition active = controller.ActiveStep;
            if (active == null || !controller.IsStepActive ||
                active.kind != RackAssemblyStepKind.Instruction || !active.waitForConfirmation)
            {
                execution = BpfAuthorityExecutionResult.Reject("instruction_not_confirmable");
                return true;
            }

            // 同一步骤只允许确认推进一次：第二个请求到达时 active 已被消费。
            controller.ConfirmInstruction();
            execution = BpfAuthorityExecutionResult.Ok(true, active.name);
            return true;
        }

        public string CaptureState()
        {
            TexCore_RackAssemblyController controller = FindController();
            if (controller == null || controller.CollaborationStepCount == 0)
            {
                return string.Empty;
            }

            string state = BpfCollabJson.FromPairs(
                "controller", controller.name,
                "stepIndex", controller.ActiveStepIndex.ToString(),
                "active", controller.IsStepActive ? "True" : "False",
                "stepName", controller.ActiveStepName,
                "completed", JoinInts(controller.CaptureCompletedTargetIndices()),
                "stepCount", controller.CollaborationStepCount.ToString(),
                "targetCount", controller.ActiveStepTargetCount.ToString(),
                "allCompleted", controller.IsStepActive && controller.ActiveStepTargetCount > 0 &&
                    controller.CompletedTargetIndices.Count >= controller.ActiveStepTargetCount
                    ? "True" : "False");
            return state;
        }

        public bool ApplyRemoteState(string stateJson, int stateVersion)
        {
            if (string.IsNullOrEmpty(stateJson)) return true;
            TexCore_RackAssemblyController controller = FindController();
            if (controller == null)
            {
                bool activeNode = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                    StringComparison.Ordinal);
                return !activeNode;
            }

            int stepIndex = BpfCollabJson.GetInt(stateJson, "stepIndex", controller.ActiveStepIndex);
            bool active = BpfCollabJson.GetBool(stateJson, "active", controller.IsStepActive);
            string stepName = BpfCollabJson.Get(stateJson, "stepName", string.Empty);
            List<int> completed = ParseInts(BpfCollabJson.Get(stateJson, "completed", string.Empty));
            controller.ApplyCollaborationState(stepIndex, active, completed, stepName);
            return true;
        }

        public void OnRoomReset()
        {
            // 状态由下一次 TopicState/快照重建，无缓存需清理。
        }

        private TexCore_RackAssemblyController FindController()
        {
            TexCore_RackAssemblyController[] controllers =
                FindObjectsOfType<TexCore_RackAssemblyController>(true);
            if (controllers.Length == 0)
            {
                return null;
            }

            string prefix = nodeName == BpfCollaborationScope.M07 ? "07" : "06";
            TexCore_RackAssemblyController fallback = null;
            for (int i = 0; i < controllers.Length; i++)
            {
                TexCore_RackAssemblyController controller = controllers[i];
                if (controller == null) continue;
                string recorded = controller.NetworkNodeNameForCollaboration;
                if (!string.IsNullOrEmpty(recorded) && recorded == nodeName)
                {
                    return controller;
                }

                if (string.IsNullOrEmpty(recorded) &&
                    !string.IsNullOrEmpty(controller.CollaborationPrefix) &&
                    controller.CollaborationPrefix.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (fallback == null || controller.IsStepActive)
                    {
                        fallback = controller;
                    }
                }
                else if (fallback == null)
                {
                    fallback = controller;
                }
            }

            return fallback;
        }

        private static string JoinInts(List<int> values)
        {
            if (values == null || values.Count == 0) return string.Empty;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(values[i]);
            }

            return sb.ToString();
        }

        private static List<int> ParseInts(string csv)
        {
            List<int> values = new List<int>();
            if (string.IsNullOrEmpty(csv)) return values;
            string[] parts = csv.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                int value;
                if (int.TryParse(parts[i], out value)) values.Add(value);
            }

            return values;
        }

        private static string ExtractCommand(string actionKey)
        {
            if (string.IsNullOrEmpty(actionKey)) return string.Empty;
            int separator = actionKey.IndexOf('|');
            return separator >= 0 && separator + 1 < actionKey.Length
                ? actionKey.Substring(separator + 1)
                : actionKey;
        }
    }
}
