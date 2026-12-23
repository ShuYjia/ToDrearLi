using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// M11 流程测试全员协作适配：
    ///   - 三个复用题目（检查机器人/推至二维码/搬运至货架点）的步骤完成状态；
    ///   - M11 自己的货架入场工作流实例（与 M10 实例区分）及货架拖动位姿；
    ///   - 背包取出货架请求经 Host 校验。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM11CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M11";
        public string NodeName => BpfCollaborationScope.M11;

        private TexCore_RackEntryWorkflowStep workflow;
        private TexCore_10BackpackController backpack;
        private readonly List<IBpfNetworkStepReporter> steps = new List<IBpfNetworkStepReporter>();

        private void OnEnable()
        {
            BpfCollaborationModuleRegistry.Register(this);
        }

        private void OnDisable()
        {
            BpfCollaborationModuleRegistry.Unregister(this);
        }

        private bool referenceScanAttempted;
        private int referenceSceneHandle = -1;
        private bool wasActiveNode;

        private void EnsureReferences()
        {
            Scene activeScene = SceneManager.GetActiveScene();
            bool activeNode = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                StringComparison.Ordinal);
            bool missing = workflow == null || backpack == null || steps.Count == 0;
            bool mustRescan = !referenceScanAttempted ||
                activeScene.handle != referenceSceneHandle ||
                (activeNode && (missing || !wasActiveNode)) ||
                (wasActiveNode && !activeNode && missing);
            wasActiveNode = activeNode;
            if (!mustRescan)
            {
                return;
            }

            referenceScanAttempted = true;
            referenceSceneHandle = activeScene.handle;
            workflow = null;
            backpack = null;
            TexCore_RackEntryWorkflowStep[] all = FindObjectsOfType<TexCore_RackEntryWorkflowStep>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null &&
                    BpfCollaborationModuleRegistry.ResolveOwnerNodeName(all[i]) == BpfCollaborationScope.M11)
                {
                    workflow = all[i];
                    break;
                }
            }

            backpack = FindObjectOfType<TexCore_10BackpackController>(true);
            steps.Clear();
            MonoBehaviour[] behaviours = FindObjectsOfType<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour == null) continue;
                if (behaviour == workflow) continue;
                IBpfNetworkStepReporter reporter = behaviour as IBpfNetworkStepReporter;
                if (reporter == null) continue;
                if (BpfCollaborationModuleRegistry.ResolveOwnerNodeName(behaviour) == BpfCollaborationScope.M11)
                {
                    steps.Add(reporter);
                }
            }

            steps.Sort((a, b) => string.CompareOrdinal(
                (a as Component) != null ? (a as Component).name : string.Empty,
                (b as Component) != null ? (b as Component).name : string.Empty));
        }

        public bool TryHandleAuthorityRequest(in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult execution)
        {
            EnsureReferences();
            string command = ExtractCommand(request.ActionKey);
            string data = request.InputData;
            if (string.IsNullOrEmpty(data))
            {
                data = BpfCollabJson.Get(request.SpecialState, "data", string.Empty);
            }

            switch (command)
            {
                case "SummonRack":
                    if (backpack == null)
                    {
                        execution = BpfAuthorityExecutionResult.Reject("m11_backpack_missing");
                        return true;
                    }

                    string error;
                    if (!backpack.TryHandleCollaborationSummonRack(workflow, out error))
                    {
                        execution = BpfAuthorityExecutionResult.Reject(error ?? "summon_rack_failed");
                        return true;
                    }

                    execution = BpfAuthorityExecutionResult.Ok(true, "rack_summoned");
                    return true;
                default:
                    execution = default;
                    return false;
            }
        }

        public string CaptureState()
        {
            EnsureReferences();
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (workflow != null)
            {
                foreach (KeyValuePair<string, string> pair in BpfCollabJson.Parse(workflow.CaptureCollaborationState()))
                {
                    map["w." + pair.Key] = pair.Value;
                }
            }

            if (backpack != null)
            {
                bool activeOwner = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                    System.StringComparison.Ordinal);
                map["b.summoned"] = activeOwner && backpack.IsRackSummoned ? "True" : "False";
            }

            if (steps.Count > 0)
            {
                map["stepCount"] = steps.Count.ToString();
                for (int i = 0; i < steps.Count; i++)
                {
                    Component component = steps[i] as Component;
                    ITexCoreUserCompletionStatus status = steps[i] as ITexCoreUserCompletionStatus;
                    bool done = status != null && status.WasCompletedByUser;
                    TexCore_InteracterBase interacter = steps[i] as TexCore_InteracterBase;
                    if (!done && interacter != null)
                    {
                        done = interacter.state == FinishState.已完成;
                    }

                    map["s" + i + ".name"] = component != null ? component.name : string.Empty;
                    map["s" + i + ".done"] = done ? "True" : "False";
                }
            }

            return map.Count > 0 ? BpfCollabJson.Serialize(map) : string.Empty;
        }

        public bool ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            if (string.IsNullOrEmpty(stateJson)) return true;
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
            if (map.Count == 0) return true;

            bool summoned = BpfCollabJson.GetBool(stateJson, "b.summoned", false);
            bool activeOwner = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                System.StringComparison.Ordinal);
            Dictionary<string, string> workflowMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in map)
            {
                if (pair.Key.StartsWith("w.", StringComparison.Ordinal))
                {
                    workflowMap[pair.Key.Substring(2)] = pair.Value;
                }
            }

            if (workflowMap.Count > 0 && workflow == null)
            {
                return !activeOwner;
            }

            if (activeOwner && map.ContainsKey("b.summoned") && backpack == null && workflow == null)
            {
                return false;
            }

            if (backpack != null && activeOwner)
            {
                // 只有 M11 成为当前活动节点时才允许改写共享背包绑定。
                TexCore_10BackpackController.ApplyRemoteBindingForCollaboration(workflow, summoned);
            }

            if (workflow != null && workflowMap.Count > 0)
            {
                workflow.ApplyCollaborationState(BpfCollabJson.Serialize(workflowMap), stateVersion);
            }

            // 步骤完成视觉：按 Host 权威完成位补做远端完成（不触发本地请求/切题）。
            for (int i = 0; i < steps.Count; i++)
            {
                string name = BpfCollabJson.Get(stateJson, "s" + i + ".name", string.Empty);
                if (!string.Equals(name, (steps[i] as Component) != null ? (steps[i] as Component).name : string.Empty,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                if (BpfCollabJson.GetBool(stateJson, "s" + i + ".done", false))
                {
                    ITexCoreUserCompletionStatus status = steps[i] as ITexCoreUserCompletionStatus;
                    if (status == null || !status.WasCompletedByUser)
                    {
                        steps[i].ApplyRemoteCompletion(0);
                    }
                }
            }

            return true;
        }

        public void OnRoomReset()
        {
            workflow = null;
            backpack = null;
            steps.Clear();
            referenceScanAttempted = false;
            referenceSceneHandle = -1;
            wasActiveNode = false;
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
