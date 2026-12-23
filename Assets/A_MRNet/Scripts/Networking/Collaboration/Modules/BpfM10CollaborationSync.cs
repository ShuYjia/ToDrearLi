using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// M10 货架入场全员协作适配：
    ///   - 背包取出货架请求由 Host 校验；
    ///   - Client 本地拖动货架时上报候选位姿，Host 权威吸附入口二维码/接驳/驱动机器人；
    ///   - 工作流阶段、目标进度、已入场副本与货架/机器人位姿广播给全员。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM10CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M10";
        public string NodeName => BpfCollaborationScope.M10;

        private TexCore_RackEntryWorkflowStep workflow;
        private TexCore_10BackpackController backpack;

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
            bool missing = workflow == null || backpack == null;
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
                    BpfCollaborationModuleRegistry.ResolveOwnerNodeName(all[i]) == BpfCollaborationScope.M10)
                {
                    workflow = all[i];
                    break;
                }
            }

            backpack = FindObjectOfType<TexCore_10BackpackController>(true);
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
                        execution = BpfAuthorityExecutionResult.Reject("m10_backpack_missing");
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
                // M10/M11 复用同一背包控制器：只有当前活动节点有权绑定，
                // 避免快照里另一节点的模块状态覆盖当前背包/工作流视图。
                if (workflow != null)
                {
                    TexCore_10BackpackController.ApplyRemoteBindingForCollaboration(workflow, summoned);
                }
                else
                {
                    backpack.ApplyCollaborationSummonedState(summoned);
                }
            }

            if (workflow != null && workflowMap.Count > 0)
            {
                workflow.ApplyCollaborationState(BpfCollabJson.Serialize(workflowMap), stateVersion);
            }

            return true;
        }

        public void OnRoomReset()
        {
            workflow = null;
            backpack = null;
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
