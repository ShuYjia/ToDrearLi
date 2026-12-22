using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// M09 机器人入场全员协作适配：
    ///   - 32 个 AGV 配网检查点（29 按钮 + 3 输入框）顺序与输入值同步；
    ///   - 8 个拆钉步骤与最近固定钉分配由 Host 计算并广播；
    ///   - 机器人位姿由移动方上报，Host 校验/应用后广播给全员。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM09CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M09";
        public string NodeName => BpfCollaborationScope.M09;

        private TexCore_PassiveUIEventStep checkpointStep;
        private TexCore_M09DrillNearestScrew drillNearest;
        private TexCore_M09RobotTranslationOnly robot;
        private Vector3 lastSentRobotPosition;
        private Quaternion lastSentRobotRotation = Quaternion.identity;
        private bool hasLastSentRobotPose;
        private float nextRobotMoveRequestTime;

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
            TexCore_PassiveUIEventStep[] steps =
                FindObjectsOfType<TexCore_PassiveUIEventStep>(true);
            for (int i = 0; i < steps.Length; i++)
            {
                if (steps[i] != null && steps[i].CheckpointCount > 0 &&
                    (checkpointStep == null || steps[i].CheckpointCount > checkpointStep.CheckpointCount))
                {
                    checkpointStep = steps[i];
                }
            }

            drillNearest = FindObjectOfType<TexCore_M09DrillNearestScrew>(true);
            TexCore_M09RobotTranslationOnly[] robots =
                FindObjectsOfType<TexCore_M09RobotTranslationOnly>(true);
            if (robots.Length > 0)
            {
                robot = robots[0];
                for (int i = 0; i < robots.Length; i++)
                {
                    if (robots[i] != null && robots[i].name.StartsWith("AGV", StringComparison.Ordinal))
                    {
                        robot = robots[i];
                        break;
                    }
                }
            }
        }

        private void Update()
        {
            if (!BpfCollaborationRequestApi.IsPlayingClient() || BpfStepAuthority.IsRemoteApplying)
            {
                return;
            }

            if (BpfStepAuthority.ActiveNodeName() != BpfCollaborationScope.M09)
            {
                return;
            }

            EnsureReferences();
            if (robot == null) return;
            Transform body = robot.BodyTransform;
            if (body == null) return;

            Vector3 position = body.position;
            Quaternion rotation = body.rotation;
            if (!hasLastSentRobotPose)
            {
                lastSentRobotPosition = position;
                lastSentRobotRotation = rotation;
                hasLastSentRobotPose = true;
                return;
            }

            if (Time.unscaledTime < nextRobotMoveRequestTime)
            {
                return;
            }

            if (Vector3.Distance(position, lastSentRobotPosition) < 0.02f &&
                Quaternion.Angle(rotation, lastSentRobotRotation) < 2f)
            {
                return;
            }

            nextRobotMoveRequestTime = Time.unscaledTime + 0.1f;
            lastSentRobotPosition = position;
            lastSentRobotRotation = rotation;
            BpfCollaborationRequestApi.RequestModuleAction(
                "M09", "RobotMove", SerializePose(position, rotation));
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
                case "Checkpoint":
                    return HandleCheckpoint(data, out execution);
                case "RobotMove":
                    return HandleRobotMove(data, out execution);
                default:
                    execution = default;
                    return false;
            }
        }

        private bool HandleCheckpoint(string data, out BpfAuthorityExecutionResult execution)
        {
            if (checkpointStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m09_checkpoint_step_missing");
                return true;
            }

            int index;
            if (!int.TryParse(BpfCollabJson.Get(data, "index", string.Empty),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
            {
                execution = BpfAuthorityExecutionResult.Reject("checkpoint_index_invalid");
                return true;
            }

            string value = BpfCollabJson.Get(data, "value", string.Empty);
            string error;
            if (!checkpointStep.TryHandleCollaborationCheckpoint(index, value, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "checkpoint_rejected");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "checkpoint=" + index);
            return true;
        }

        private bool HandleRobotMove(string data, out BpfAuthorityExecutionResult execution)
        {
            if (robot == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m09_robot_missing");
                return true;
            }

            Vector3 position = new Vector3(
                ReadFloat(data, "x"), ReadFloat(data, "y"), ReadFloat(data, "z"));
            Quaternion rotation = new Quaternion(
                ReadFloat(data, "qx"), ReadFloat(data, "qy"), ReadFloat(data, "qz"), ReadFloat(data, "qw", 1f));
            Transform body = robot.BodyTransform;
            bool changed = body == null ||
                Vector3.Distance(body.position, position) >= 0.005f ||
                Quaternion.Angle(body.rotation, rotation) >= 0.5f;
            if (changed)
            {
                robot.ApplyCollaborationPose(position, rotation);
            }

            execution = BpfAuthorityExecutionResult.Ok(changed, SerializePose(position, rotation));
            return true;
        }

        public string CaptureState()
        {
            EnsureReferences();
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (checkpointStep != null)
            {
                MergeWithPrefix(map, "p.", checkpointStep.BuildCollaborationState());
            }

            if (drillNearest != null)
            {
                try
                {
                    MergeWithPrefix(map, "d.", drillNearest.CaptureCollaborationState());
                }
                catch (Exception)
                {
                }
            }

            if (robot != null && robot.BodyTransform != null)
            {
                Transform body = robot.BodyTransform;
                map["r.x"] = body.position.x.ToString("F4", CultureInfo.InvariantCulture);
                map["r.y"] = body.position.y.ToString("F4", CultureInfo.InvariantCulture);
                map["r.z"] = body.position.z.ToString("F4", CultureInfo.InvariantCulture);
                map["r.qx"] = body.rotation.x.ToString("F4", CultureInfo.InvariantCulture);
                map["r.qy"] = body.rotation.y.ToString("F4", CultureInfo.InvariantCulture);
                map["r.qz"] = body.rotation.z.ToString("F4", CultureInfo.InvariantCulture);
                map["r.qw"] = body.rotation.w.ToString("F4", CultureInfo.InvariantCulture);
            }

            return map.Count > 0 ? BpfCollabJson.Serialize(map) : string.Empty;
        }

        public void ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            if (string.IsNullOrEmpty(stateJson)) return;
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
            if (map.Count == 0) return;

            string checkpointJson = ExtractWithPrefix(map, "p.");
            if (checkpointStep != null && !string.IsNullOrEmpty(checkpointJson))
            {
                checkpointStep.ApplyCollaborationState(checkpointJson, stateVersion);
            }

            string drillJson = ExtractWithPrefix(map, "d.");
            if (drillNearest != null && !string.IsNullOrEmpty(drillJson))
            {
                drillNearest.ApplyCollaborationState(drillJson, stateVersion);
            }

            if (robot != null && map.ContainsKey("r.x"))
            {
                Vector3 position = new Vector3(
                    ReadFloat(stateJson, "r.x"), ReadFloat(stateJson, "r.y"), ReadFloat(stateJson, "r.z"));
                Quaternion rotation = new Quaternion(
                    ReadFloat(stateJson, "r.qx"), ReadFloat(stateJson, "r.qy"),
                    ReadFloat(stateJson, "r.qz"), ReadFloat(stateJson, "r.qw", 1f));
                robot.ApplyCollaborationPose(position, rotation);
                lastSentRobotPosition = position;
                lastSentRobotRotation = rotation;
                hasLastSentRobotPose = true;
            }
        }

        public void OnRoomReset()
        {
            checkpointStep = null;
            drillNearest = null;
            robot = null;
            hasLastSentRobotPose = false;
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

        private static void MergeWithPrefix(Dictionary<string, string> target, string prefix, string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            foreach (KeyValuePair<string, string> pair in BpfCollabJson.Parse(json))
            {
                target[prefix + pair.Key] = pair.Value;
            }
        }

        private static string ExtractWithPrefix(Dictionary<string, string> source, string prefix)
        {
            Dictionary<string, string> inner = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in source)
            {
                if (pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    inner[pair.Key.Substring(prefix.Length)] = pair.Value;
                }
            }

            return inner.Count > 0 ? BpfCollabJson.Serialize(inner) : string.Empty;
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
