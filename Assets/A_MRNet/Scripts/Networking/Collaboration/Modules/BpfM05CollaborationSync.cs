using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// M05 划线贴码全员协作适配：
    ///   - 绘制：背包召唤、激光吸附/开关、基准点标记、墨斗线段候选均由 Host 校验执行；
    ///   - 贴码：二维码召唤与配对顺序/完成位同步；
    ///   - 客户端应用权威状态时只刷新视觉，不触发本地切题。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM05CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M05";
        public string NodeName => BpfCollaborationScope.M05;

        private TexCore_M05DrawStep drawStep;
        private TexCore_M05QrPasteStep qrStep;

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
            bool missing = drawStep == null || qrStep == null;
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
            TexCore_M05DrawStep[] drawSteps = FindObjectsOfType<TexCore_M05DrawStep>(true);
            drawStep = drawSteps.Length > 0 ? drawSteps[0] : null;
            TexCore_M05QrPasteStep[] qrSteps = FindObjectsOfType<TexCore_M05QrPasteStep>(true);
            qrStep = qrSteps.Length > 0 ? qrSteps[0] : null;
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
                case "DrawBackpack":
                    return HandleDrawBackpack(data, out execution);
                case "LaserSnap":
                    return HandleLaserSnap(out execution);
                case "LaserSwitch":
                    return HandleLaserSwitch(out execution);
                case "MarkDatum":
                    return HandleMarkDatum(data, out execution);
                case "DrawSegment":
                    return HandleDrawSegment(data, out execution);
                case "QrBackpack":
                    return HandleQrBackpack(data, out execution);
                case "QrPaste":
                    return HandleQrPaste(data, out execution);
                default:
                    execution = default;
                    return false;
            }
        }

        private bool HandleDrawBackpack(string action, out BpfAuthorityExecutionResult execution)
        {
            if (drawStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_draw_step_missing");
                return true;
            }

            string error;
            if (!drawStep.TryHandleCollaborationBackpackAction(action, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "draw_backpack_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, action);
            return true;
        }

        private bool HandleLaserSnap(out BpfAuthorityExecutionResult execution)
        {
            if (drawStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_draw_step_missing");
                return true;
            }

            string error;
            if (!drawStep.TryHandleCollaborationLaserSnap(out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "laser_snap_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "laser_snapped");
            return true;
        }

        private bool HandleLaserSwitch(out BpfAuthorityExecutionResult execution)
        {
            if (drawStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_draw_step_missing");
                return true;
            }

            string error;
            if (!drawStep.TryHandleCollaborationLaserSwitch(out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "laser_switch_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "laser_on");
            return true;
        }

        private bool HandleQrBackpack(string action, out BpfAuthorityExecutionResult execution)
        {
            if (qrStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_qr_step_missing");
                return true;
            }

            string error;
            if (!qrStep.TryHandleCollaborationQrBackpack(action, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "qr_backpack_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, action);
            return true;
        }

        private bool HandleMarkDatum(string data, out BpfAuthorityExecutionResult execution)
        {
            if (drawStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_draw_step_missing");
                return true;
            }

            int index;
            if (!int.TryParse(data, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
            {
                index = -1;
            }

            string error;
            if (!drawStep.TryHandleCollaborationMarkDatum(index, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "datum_mark_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, index.ToString());
            return true;
        }

        private bool HandleDrawSegment(string data, out BpfAuthorityExecutionResult execution)
        {
            if (drawStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_draw_step_missing");
                return true;
            }

            Vector3 start = ReadVector(data, "s");
            Vector3 end = ReadVector(data, "e");
            bool matched;
            string error;
            if (!drawStep.TryHandleCollaborationDrawCandidate(start, end, out matched, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "draw_candidate_failed");
                return true;
            }

            execution = new BpfAuthorityExecutionResult
            {
                Accepted = true,
                StateChanged = true,
                Reason = matched ? string.Empty : "incorrect_segment",
                AuthoritativeState = matched ? "matched" : "incorrect_segment",
            };
            return true;
        }

        private bool HandleQrPaste(string data, out BpfAuthorityExecutionResult execution)
        {
            if (qrStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m05_qr_step_missing");
                return true;
            }

            int pairId;
            if (!int.TryParse(data, NumberStyles.Integer, CultureInfo.InvariantCulture, out pairId))
            {
                pairId = -1;
            }

            string error;
            if (!qrStep.TryHandleCollaborationQrPaste(pairId, out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "qr_paste_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, pairId.ToString());
            return true;
        }

        public string CaptureState()
        {
            EnsureReferences();
            string drawState = drawStep != null ? drawStep.CaptureCollaborationState() : string.Empty;
            string qrState = qrStep != null ? qrStep.CaptureCollaborationState() : string.Empty;
            if (string.IsNullOrEmpty(drawState) && string.IsNullOrEmpty(qrState))
            {
                return string.Empty;
            }

            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            MergeWithPrefix(map, "d.", drawState);
            MergeWithPrefix(map, "q.", qrState);
            return BpfCollabJson.Serialize(map);
        }

        public bool ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            if (string.IsNullOrEmpty(stateJson)) return true;
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
            if (map.Count == 0) return true;

            string drawState = ExtractWithPrefix(map, "d.");
            string qrState = ExtractWithPrefix(map, "q.");
            bool missingDraw = !string.IsNullOrEmpty(drawState) && drawStep == null;
            bool missingQr = !string.IsNullOrEmpty(qrState) && qrStep == null;
            if (missingDraw || missingQr)
            {
                bool activeNode = string.Equals(BpfStepAuthority.ActiveNodeName(), NodeName,
                    StringComparison.Ordinal);
                return !activeNode;
            }

            if (drawStep != null && !string.IsNullOrEmpty(drawState))
            {
                drawStep.ApplyCollaborationState(drawState, stateVersion);
            }

            if (qrStep != null && !string.IsNullOrEmpty(qrState))
            {
                qrStep.ApplyCollaborationState(qrState, stateVersion);
            }

            return true;
        }

        public void OnRoomReset()
        {
            drawStep = null;
            qrStep = null;
            referenceScanAttempted = false;
            referenceSceneHandle = -1;
            wasActiveNode = false;
        }

        private static void MergeWithPrefix(Dictionary<string, string> target, string prefix, string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            Dictionary<string, string> source = BpfCollabJson.Parse(json);
            foreach (KeyValuePair<string, string> pair in source)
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

        private static Vector3 ReadVector(string json, string prefix)
        {
            float x = ReadFloat(json, prefix + "x");
            float y = ReadFloat(json, prefix + "y");
            float z = ReadFloat(json, prefix + "z");
            return new Vector3(x, y, z);
        }

        private static float ReadFloat(string json, string key)
        {
            float value;
            return float.TryParse(BpfCollabJson.Get(json, key, "0"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : 0f;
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
