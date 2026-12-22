using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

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
        private Vector3 lastSentPosition;
        private Quaternion lastSentRotation = Quaternion.identity;
        private bool hasLastSentPose;
        private float nextPoseRequestTime;

        private void OnEnable()
        {
            BpfCollaborationModuleRegistry.Register(this);
        }

        private void OnDisable()
        {
            BpfCollaborationModuleRegistry.Unregister(this);
        }

        private bool referenceScanAttempted;

        private void EnsureReferences()
        {
            if (referenceScanAttempted)
            {
                return;
            }

            referenceScanAttempted = true;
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

        private void Update()
        {
            if (!BpfCollaborationRequestApi.IsPlayingClient() || BpfStepAuthority.IsRemoteApplying)
            {
                return;
            }

            if (BpfStepAuthority.ActiveNodeName() != BpfCollaborationScope.M10)
            {
                return;
            }

            EnsureReferences();
            if (workflow == null || !workflow.IsStepActive || workflow.IsCompleted)
            {
                hasLastSentPose = false;
                return;
            }

            if (workflow.GuidanceState != RackEntryGuidanceState.MoveRackToEntryQr)
            {
                hasLastSentPose = false;
                return;
            }

            Transform rack = workflow.RackTransform;
            Vector3 position = rack.position;
            Quaternion rotation = rack.rotation;
            if (!hasLastSentPose)
            {
                lastSentPosition = position;
                lastSentRotation = rotation;
                hasLastSentPose = true;
                return;
            }

            if (Time.unscaledTime < nextPoseRequestTime)
            {
                return;
            }

            if (Vector3.Distance(position, lastSentPosition) < 0.02f &&
                Quaternion.Angle(rotation, lastSentRotation) < 2f)
            {
                return;
            }

            nextPoseRequestTime = Time.unscaledTime + 0.1f;
            lastSentPosition = position;
            lastSentRotation = rotation;
            BpfCollaborationRequestApi.RequestModuleAction("M10", "RackPose", SerializePose(position, rotation));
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
                case "RackPose":
                    if (workflow == null)
                    {
                        execution = BpfAuthorityExecutionResult.Reject("m10_workflow_missing");
                        return true;
                    }

                    Vector3 position = new Vector3(
                        ReadFloat(data, "x"), ReadFloat(data, "y"), ReadFloat(data, "z"));
                    Quaternion rotation = new Quaternion(
                        ReadFloat(data, "qx"), ReadFloat(data, "qy"), ReadFloat(data, "qz"), ReadFloat(data, "qw", 1f));
                    bool changed = workflow.ApplyCollaborationRackPose(position, rotation);
                    execution = changed
                        ? BpfAuthorityExecutionResult.Ok(true, SerializePose(position, rotation))
                        : BpfAuthorityExecutionResult.Ok(false);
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

        public void ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            if (string.IsNullOrEmpty(stateJson)) return;
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
            if (map.Count == 0) return;

            bool summoned = BpfCollabJson.GetBool(stateJson, "b.summoned", false);
            bool activeOwner = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                System.StringComparison.Ordinal);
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

            Dictionary<string, string> workflowMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in map)
            {
                if (pair.Key.StartsWith("w.", StringComparison.Ordinal))
                {
                    workflowMap[pair.Key.Substring(2)] = pair.Value;
                }
            }

            if (workflow != null && workflowMap.Count > 0)
            {
                workflow.ApplyCollaborationState(BpfCollabJson.Serialize(workflowMap), stateVersion);
                hasLastSentPose = false;
            }
        }

        public void OnRoomReset()
        {
            workflow = null;
            backpack = null;
            hasLastSentPose = false;
            referenceScanAttempted = false;
        }

        private static string SerializePose(Vector3 position, Quaternion rotation)
        {
            return BpfCollabJson.FromPairs(
                "x", position.x.ToString("F4", CultureInfo.InvariantCulture),
                "y", position.y.ToString("F4", CultureInfo.InvariantCulture),
                "z", position.z.ToString("F4", CultureInfo.InvariantCulture),
                "qx", rotation.x.ToString("F4", CultureInfo.InvariantCulture),
                "qy", rotation.y.ToString("F4", CultureInfo.InvariantCulture),
                "qz", rotation.z.ToString("F4", CultureInfo.InvariantCulture),
                "qw", rotation.w.ToString("F4", CultureInfo.InvariantCulture));
        }

        private static float ReadFloat(string json, string key, float fallback = 0f)
        {
            float value;
            return float.TryParse(BpfCollabJson.Get(json, key, fallback.ToString(CultureInfo.InvariantCulture)),
                NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : fallback;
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
