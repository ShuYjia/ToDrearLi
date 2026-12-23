using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// M09 机器人入场全员协作适配：
    ///   - 32 个 AGV 配网检查点（29 按钮 + 3 输入框）顺序与输入值同步；
    ///   - 8 个拆钉步骤与最近固定钉分配由 Host 计算并广播；
    ///   - 机器人位姿由统一连续物体通道同步，模块状态不再携带位姿。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM09CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M09";
        public string NodeName => BpfCollaborationScope.M09;

        private TexCore_PassiveUIEventStep checkpointStep;
        private TexCore_M09DrillNearestScrew drillNearest;
        private TexCore_M09RobotTranslationOnly robot;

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
            bool missing = checkpointStep == null || drillNearest == null || robot == null;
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
            checkpointStep = null;
            drillNearest = null;
            robot = null;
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

            if (robot != null)
            {
                map["r.active"] = robot.gameObject.activeInHierarchy ? "True" : "False";
            }

            return map.Count > 0 ? BpfCollabJson.Serialize(map) : string.Empty;
        }

        public bool ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            if (string.IsNullOrEmpty(stateJson)) return true;
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
            if (map.Count == 0) return true;

            bool activeNode = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                StringComparison.Ordinal);
            string checkpointJson = ExtractWithPrefix(map, "p.");
            string drillJson = ExtractWithPrefix(map, "d.");
            bool missing = (!string.IsNullOrEmpty(checkpointJson) && checkpointStep == null) ||
                (!string.IsNullOrEmpty(drillJson) && drillNearest == null) ||
                (map.ContainsKey("r.active") && robot == null);
            if (missing)
            {
                return !activeNode;
            }

            if (robot != null && map.ContainsKey("r.active"))
            {
                bool active = BpfCollabJson.GetBool(map, "r.active", true);
                if (robot.gameObject.activeSelf != active)
                {
                    robot.gameObject.SetActive(active);
                }
            }

            if (checkpointStep != null && !string.IsNullOrEmpty(checkpointJson))
            {
                checkpointStep.ApplyCollaborationState(checkpointJson, stateVersion);
            }

            if (drillNearest != null && !string.IsNullOrEmpty(drillJson))
            {
                drillNearest.ApplyCollaborationState(drillJson, stateVersion);
            }

            return true;
        }

        public void OnRoomReset()
        {
            checkpointStep = null;
            drillNearest = null;
            robot = null;
            referenceScanAttempted = false;
            referenceSceneHandle = -1;
            wasActiveNode = false;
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
