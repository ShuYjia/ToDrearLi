using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// M08 充电桩安装全员协作适配：
    ///   - 8 颗螺丝完成位掩码、第一颗未完成顺序、动画触发索引；
    ///   - 箱盖门禁（8 螺丝全完成/箱盖已移开才放行）；
    ///   - 背包召唤状态由 Host 校验并广播；
    ///   - 其余通用放置/点击步骤走统一 ModuleComplete/BusinessClick 路径。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM08CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M08";
        public string NodeName => BpfCollaborationScope.M08;

        private TexCore_0809M08ScrewSequence screwSequence;
        private TexCore_M08BoxLidGate lidGate;
        private TexCore_08BackpackController backpack;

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
            bool missing = screwSequence == null || backpack == null;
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
            screwSequence = FindObjectOfType<TexCore_0809M08ScrewSequence>(true);
            lidGate = FindObjectOfType<TexCore_M08BoxLidGate>(true);
            backpack = FindObjectOfType<TexCore_08BackpackController>(true);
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
                case "Summon":
                case "Summon08":
                    if (backpack == null)
                    {
                        execution = BpfAuthorityExecutionResult.Reject("m08_backpack_missing");
                        return true;
                    }

                    string summonError;
                    if (!backpack.TryHandleCollaborationSummon(data, out summonError))
                    {
                        execution = BpfAuthorityExecutionResult.Reject(summonError ?? "summon_rejected");
                        return true;
                    }

                    execution = BpfAuthorityExecutionResult.Ok(true, data);
                    return true;
                case "CompleteScrew":
                    if (screwSequence == null)
                    {
                        execution = BpfAuthorityExecutionResult.Reject("m08_sequence_missing");
                        return true;
                    }

                    int index;
                    if (!int.TryParse(data, out index))
                    {
                        index = BpfCollabJson.GetInt(BpfCollabJson.Parse(data), "index", -1);
                    }

                    string screwError;
                    if (!screwSequence.TryHandleCollaborationCompleteScrew(index, out screwError))
                    {
                        execution = BpfAuthorityExecutionResult.Reject(screwError ?? "screw_rejected");
                        return true;
                    }

                    execution = BpfAuthorityExecutionResult.Ok(true, index.ToString());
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
            if (screwSequence != null)
            {
                try
                {
                    MergeWithPrefix(map, "s.", screwSequence.CaptureCollaborationState());
                }
                catch (Exception)
                {
                    // 场景未就绪/非 08 时忽略。
                }
            }

            if (backpack != null)
            {
                map["b.activeKey"] = backpack.ActiveKey;
                map["b.summonedKey"] = backpack.IsActiveSourceSummoned ? backpack.ActiveKey : string.Empty;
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
            string seqJson = ExtractWithPrefix(map, "s.");
            if ((!string.IsNullOrEmpty(seqJson) && screwSequence == null) ||
                (map.ContainsKey("b.activeKey") && backpack == null))
            {
                return !activeNode;
            }

            if (screwSequence != null && !string.IsNullOrEmpty(seqJson))
            {
                screwSequence.ApplyCollaborationState(seqJson, stateVersion);
                if (lidGate != null)
                {
                    lidGate.ApplyCollaborationState(
                        screwSequence.IsCollaborationLidDone,
                        screwSequence.AreAllCollaborationScrewsDone);
                }
            }

            if (backpack != null && map.ContainsKey("b.activeKey"))
            {
                backpack.ApplyCollaborationSummonState(
                    BpfCollabJson.Get(stateJson, "b.activeKey", string.Empty),
                    BpfCollabJson.Get(stateJson, "b.summonedKey", string.Empty));
            }

            return true;
        }

        public void OnRoomReset()
        {
            screwSequence = null;
            lidGate = null;
            backpack = null;
            referenceScanAttempted = false;
            referenceSceneHandle = -1;
            wasActiveNode = false;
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
