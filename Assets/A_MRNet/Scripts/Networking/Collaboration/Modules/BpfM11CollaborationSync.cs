using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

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

        private void Update()
        {
            if (!BpfCollaborationRequestApi.IsPlayingClient() || BpfStepAuthority.IsRemoteApplying)
            {
                return;
            }

            if (BpfStepAuthority.ActiveNodeName() != BpfCollaborationScope.M11)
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
            BpfCollaborationRequestApi.RequestModuleAction("M11", "RackPose", SerializePose(position, rotation));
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
                case "RackPose":
                    if (workflow == null)
                    {
                        execution = BpfAuthorityExecutionResult.Reject("m11_workflow_missing");
                        return true;
                    }

                    Vector3 position = new Vector3(
                        ReadFloat(data, "x"), ReadFloat(data, "y"), ReadFloat(data, "z"));
                    Quaternion rotation = new Quaternion(
                        ReadFloat(data, "qx"), ReadFloat(data, "qy"),
                        ReadFloat(data, "qz"), ReadFloat(data, "qw", 1f));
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

            return BpfCollabJson.Serialize(map);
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
                // 只有 M11 成为当前活动节点时才允许改写共享背包绑定。
                TexCore_10BackpackController.ApplyRemoteBindingForCollaboration(workflow, summoned);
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
        }

        public void OnRoomReset()
        {
            workflow = null;
            backpack = null;
            steps.Clear();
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
