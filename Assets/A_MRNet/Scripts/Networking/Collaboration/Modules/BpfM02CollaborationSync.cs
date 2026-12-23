using System;
using System.Collections.Generic;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// M02 服务器系统安装全员协作适配：
    ///   - 输入校验/ IP 配置的实际字段值与校验结果经 Host 权威执行并广播；
    ///   - IP 截图分页、U 盘召唤状态同步；
    ///   - 共享房间强制绕过自适应训练门禁，不启动训练也不落地记录。
    /// Host 执行复用原步骤的 TryValidate / TryExecuteRemoteSubmit 入口。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfM02CollaborationSync : MonoBehaviour, IBpfCollaborativeModule
    {
        public string ModuleKey => "M02";
        public string NodeName => BpfCollaborationScope.M02;

        private TexCore_M02ServerInstallBootstrap bootstrap;
        private TexCore_M02InputValidationStep[] inputSteps = new TexCore_M02InputValidationStep[0];
        private TexCore_M02IpConfigurationStep ipStep;
        private string pendingRemoteStateJson = string.Empty;
        private int pendingRemoteStateVersion;
        private bool warnedMissingRemoteBootstrap;

        private void OnEnable()
        {
            BpfCollaborationModuleRegistry.Register(this);
        }

        private void OnDisable()
        {
            BpfCollaborationModuleRegistry.Unregister(this);
        }

        private void Update()
        {
            if (!string.IsNullOrEmpty(pendingRemoteStateJson))
            {
                EnsureReferences();
                if (bootstrap != null && bootstrap.HasCompleteBindings)
                {
                    string pendingJson = pendingRemoteStateJson;
                    int pendingVersion = pendingRemoteStateVersion;
                    pendingRemoteStateJson = string.Empty;
                    bool previousRemoteApplying = BpfStepAuthority.IsRemoteApplying;
                    BpfStepAuthority.SetRemoteApplying(true);
                    try
                    {
                        ApplyRemoteStateInternal(pendingJson, pendingVersion);
                    }
                    finally
                    {
                        BpfStepAuthority.SetRemoteApplying(previousRemoteApplying);
                    }
                }
            }

            if (!BpfCollaborationRequestApi.IsPlayingClient() || BpfStepAuthority.IsRemoteApplying)
            {
                return;
            }

            EnsureReferences();
            if (ipStep != null)
            {
                string form;
                if (ipStep.TryConsumePendingFormSync(out form))
                {
                    BpfCollaborationRequestApi.RequestModuleAction("M02", "IpForm", form);
                }
            }

            for (int i = 0; i < inputSteps.Length; i++)
            {
                TexCore_M02InputValidationStep step = inputSteps[i];
                if (step == null) continue;
                string form;
                if (step.TryConsumePendingFormSync(out form))
                {
                    BpfCollaborationRequestApi.RequestModuleAction("M02", "InputForm", form);
                    break;
                }
            }
        }

        private void EnsureReferences()
        {
            if (bootstrap == null)
            {
                bootstrap = FindObjectOfType<TexCore_M02ServerInstallBootstrap>(true);
            }

            if (bootstrap != null && bootstrap.IsTrainingGateLocked && BpfCollaborationRequestApi.IsInSharedSession())
            {
                bootstrap.SetTrainingGateLocked(false);
                if (bootstrap.CompletionStep != null)
                {
                    bootstrap.CompletionStep.SetHoldForTraining(false);
                }
            }

            bool inputReferencesValid = inputSteps != null && inputSteps.Length > 0;
            if (inputReferencesValid)
            {
                for (int i = 0; i < inputSteps.Length; i++)
                {
                    if (inputSteps[i] == null)
                    {
                        inputReferencesValid = false;
                        break;
                    }
                }
            }

            if (!inputReferencesValid)
            {
                TexCore_M02InputValidationStep[] foundInputs =
                    FindObjectsOfType<TexCore_M02InputValidationStep>(true);
                if (foundInputs.Length > 0)
                {
                    inputSteps = foundInputs;
                    Array.Sort(inputSteps, (a, b) => string.CompareOrdinal(
                        a != null ? a.name : string.Empty, b != null ? b.name : string.Empty));
                }
                else
                {
                    inputSteps = new TexCore_M02InputValidationStep[0];
                }
            }

            if (ipStep == null)
            {
                TexCore_M02IpConfigurationStep[] foundIp =
                    FindObjectsOfType<TexCore_M02IpConfigurationStep>(true);
                if (foundIp.Length > 0)
                {
                    ipStep = foundIp[0];
                }
            }
        }

        public bool TryHandleAuthorityRequest(in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult execution)
        {
            EnsureReferences();
            string command = ExtractCommand(request.ActionKey);
            switch (command)
            {
                case "SummonUsb":
                    return HandleSummonUsb(out execution);
                case "IpNextPage":
                    return HandleIpNextPage(out execution);
                case "IpForm":
                    return HandleForm(ipStep, request.InputData, out execution);
                case "IpSubmit":
                    return HandleIpSubmit(request.InputData, out execution);
                case "InputForm":
                    return HandleActiveInputForm(request.InputData, out execution);
                case "InputSubmit":
                    return HandleInputSubmit(request.InputData, out execution);
                default:
                    execution = default;
                    return false;
            }
        }

        private bool HandleSummonUsb(out BpfAuthorityExecutionResult execution)
        {
            if (bootstrap == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m02_bootstrap_missing");
                return true;
            }

            string error;
            if (!bootstrap.TrySummonUsbForCollaboration(out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "usb_summon_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "usb_summoned");
            return true;
        }

        private bool HandleIpNextPage(out BpfAuthorityExecutionResult execution)
        {
            if (bootstrap == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("m02_bootstrap_missing");
                return true;
            }

            string error;
            if (!bootstrap.TryAdvanceIpPageForCollaboration(out error))
            {
                execution = BpfAuthorityExecutionResult.Reject(error ?? "ip_page_failed");
                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "ipPage=" + bootstrap.IpPageIndex);
            return true;
        }

        private bool HandleForm(TexCore_M02IpConfigurationStep step, string inputData,
            out BpfAuthorityExecutionResult execution)
        {
            if (step == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("ip_step_missing");
                return true;
            }

            string before = step.BuildFormValues() ?? string.Empty;
            step.ApplyFormValues(inputData);
            bool changed = !string.Equals(before, step.BuildFormValues() ?? string.Empty, StringComparison.Ordinal);
            execution = BpfAuthorityExecutionResult.Ok(changed, step.BuildFormValues());
            return true;
        }

        private bool HandleIpSubmit(string inputData, out BpfAuthorityExecutionResult execution)
        {
            if (ipStep == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("ip_step_missing");
                return true;
            }

            string error;
            if (!ipStep.TryExecuteRemoteSubmit(inputData, out error))
            {
                if (error == "already_completed" || error == "step_not_active")
                {
                    execution = BpfAuthorityExecutionResult.Reject(error);
                }
                else
                {
                    // 校验失败不是协议错误：广播校验提示与输入值，步骤保持未完成。
                    execution = new BpfAuthorityExecutionResult
                    {
                        Accepted = true,
                        StateChanged = true,
                        Reason = "validation_failed:" + error,
                        AuthoritativeState = ipStep.BuildFormValues(),
                    };
                }

                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "ip_completed");
            return true;
        }

        private TexCore_M02InputValidationStep FindActiveInputStep()
        {
            for (int i = 0; i < inputSteps.Length; i++)
            {
                TexCore_M02InputValidationStep step = inputSteps[i];
                if (step != null && step.IsStepActive && !step.IsCompleted)
                {
                    return step;
                }
            }

            for (int i = 0; i < inputSteps.Length; i++)
            {
                TexCore_M02InputValidationStep step = inputSteps[i];
                if (step != null && !step.IsCompleted)
                {
                    return step;
                }
            }

            return null;
        }

        private bool HandleActiveInputForm(string inputData, out BpfAuthorityExecutionResult execution)
        {
            TexCore_M02InputValidationStep step = FindActiveInputStep();
            if (step == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("input_step_missing");
                return true;
            }

            string before = step.BuildFormValues() ?? string.Empty;
            step.ApplyFormValues(inputData);
            bool changed = !string.Equals(before, step.BuildFormValues() ?? string.Empty, StringComparison.Ordinal);
            execution = BpfAuthorityExecutionResult.Ok(changed, step.BuildFormValues());
            return true;
        }

        private bool HandleInputSubmit(string inputData, out BpfAuthorityExecutionResult execution)
        {
            TexCore_M02InputValidationStep step = FindActiveInputStep();
            if (step == null)
            {
                execution = BpfAuthorityExecutionResult.Reject("input_step_missing");
                return true;
            }

            string error;
            if (!step.TryExecuteRemoteSubmit(inputData, out error))
            {
                if (error == "already_completed" || error == "step_not_active")
                {
                    execution = BpfAuthorityExecutionResult.Reject(error);
                }
                else
                {
                    execution = new BpfAuthorityExecutionResult
                    {
                        Accepted = true,
                        StateChanged = true,
                        Reason = "validation_failed:" + error,
                        AuthoritativeState = step.BuildFormValues(),
                    };
                }

                return true;
            }

            execution = BpfAuthorityExecutionResult.Ok(true, "input_completed");
            return true;
        }

        public string CaptureState()
        {
            EnsureReferences();
            if (bootstrap == null)
            {
                return string.Empty;
            }

            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            map["trainingActive"] = "False";
            map["ipPage"] = bootstrap.IpPageIndex.ToString();
            map["usbSummoned"] = bootstrap.IsUsbSummoned ? "True" : "False";

            if (ipStep != null)
            {
                map["ip.active"] = ipStep.IsStepActive ? "True" : "False";
                map["ip.done"] = ipStep.IsCompleted ? "True" : "False";
                map["ip.msg"] = ipStep.ValidationMessage ?? string.Empty;
                map["ip.form"] = ipStep.BuildFormValues() ?? string.Empty;
            }

            for (int i = 0; i < inputSteps.Length; i++)
            {
                TexCore_M02InputValidationStep step = inputSteps[i];
                if (step == null) continue;
                string prefix = "in" + i + ".";
                map[prefix + "name"] = step.name;
                map[prefix + "active"] = step.IsStepActive ? "True" : "False";
                map[prefix + "done"] = step.IsCompleted ? "True" : "False";
                map[prefix + "msg"] = step.ValidationMessage ?? string.Empty;
                map[prefix + "form"] = step.BuildFormValues() ?? string.Empty;
            }

            if (bootstrap != null && bootstrap.InstallReporters != null)
            {
                char[] bits = new char[bootstrap.InstallReporters.Count];
                for (int i = 0; i < bits.Length; i++)
                {
                    bits[i] = bootstrap.IsInstallReporterCompleted(i) ? '1' : '0';
                }

                map["installDone"] = new string(bits);
            }

            return BpfCollabJson.Serialize(map);
        }

        public bool ApplyRemoteState(string stateJson, int stateVersion)
        {
            EnsureReferences();
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson ?? string.Empty);
            if (map.Count == 0)
            {
                pendingRemoteStateJson = string.Empty;
                return true;
            }

            if (bootstrap == null)
            {
                if (!IsActiveM02Node())
                {
                    if (!warnedMissingRemoteBootstrap)
                    {
                        warnedMissingRemoteBootstrap = true;
                        BpfNetLog.Warning("Bpf|M02Sync", "m02_bootstrap_missing_ignored",
                            "M02 不是当前活动节点且 bootstrap 未安装，忽略远端 M02 状态");
                    }

                    return true;
                }

                return false;
            }

            if (!bootstrap.HasCompleteBindings)
            {
                pendingRemoteStateJson = stateJson ?? string.Empty;
                pendingRemoteStateVersion = stateVersion;
                return true;
            }

            pendingRemoteStateJson = string.Empty;
            return ApplyRemoteStateInternal(stateJson, stateVersion);
        }

        private bool ApplyRemoteStateInternal(string stateJson, int stateVersion)
        {
            EnsureReferences();
            Dictionary<string, string> map = BpfCollabJson.Parse(stateJson ?? string.Empty);
            if (map.Count == 0 || bootstrap == null)
            {
                return true;
            }

            bool activeNode = IsActiveM02Node();
            bool hasIpForm = map.ContainsKey("ip.form") || map.ContainsKey("ip.msg");
            if (hasIpForm && ipStep == null)
            {
                if (!activeNode) return true;
                pendingRemoteStateJson = stateJson ?? string.Empty;
                pendingRemoteStateVersion = stateVersion;
                return false;
            }

            if (inputSteps.Length == 0 && map.ContainsKey("in0.name"))
            {
                if (!activeNode) return true;
                pendingRemoteStateJson = stateJson ?? string.Empty;
                pendingRemoteStateVersion = stateVersion;
                return false;
            }

            int ipPage = BpfCollabJson.GetInt(map, "ipPage", 0);
            bootstrap.ApplyIpPageIndexFromCollaboration(ipPage);

            if (map.ContainsKey("usbSummoned"))
            {
                bootstrap.ApplyUsbSummonedFromCollaboration(
                    BpfCollabJson.GetBool(map, "usbSummoned", false));
            }

            if (ipStep != null)
            {
                string form = BpfCollabJson.Get(map, "ip.form", string.Empty);
                if (!string.IsNullOrEmpty(form))
                {
                    ipStep.ApplyFormValues(form);
                }

                ipStep.ApplyRemoteValidationMessage(BpfCollabJson.Get(map, "ip.msg", string.Empty));
                ipStep.ClearPendingFormSync();
            }

            Dictionary<string, string> prefixByName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in map)
            {
                if (pair.Key.StartsWith("in", StringComparison.Ordinal) &&
                    pair.Key.EndsWith(".name", StringComparison.Ordinal))
                {
                    string prefix = pair.Key.Substring(0, pair.Key.Length - "name".Length);
                    prefixByName[pair.Value] = prefix;
                }
            }

            for (int i = 0; i < inputSteps.Length; i++)
            {
                TexCore_M02InputValidationStep step = inputSteps[i];
                if (step == null) continue;
                string prefix;
                if (prefixByName.TryGetValue(step.name, out prefix))
                {
                    ApplyInputStepState(step, stateJson, prefix);
                }
            }

            return true;
        }

        private static bool IsActiveM02Node()
        {
            return string.Equals(BpfStepAuthority.ActiveNodeName(), BpfCollaborationScope.M02,
                StringComparison.Ordinal);
        }

        private static void ApplyInputStepState(TexCore_M02InputValidationStep step,
            string stateJson, string prefix)
        {
            string form = BpfCollabJson.Get(stateJson, prefix + "form", string.Empty);
            if (!string.IsNullOrEmpty(form))
            {
                step.ApplyFormValues(form);
            }

            step.ApplyRemoteValidationMessage(BpfCollabJson.Get(stateJson, prefix + "msg", string.Empty));
            step.ClearPendingFormSync();
        }

        public void OnRoomReset()
        {
            bootstrap = null;
            ipStep = null;
            inputSteps = new TexCore_M02InputValidationStep[0];
            pendingRemoteStateJson = string.Empty;
            pendingRemoteStateVersion = 0;
            warnedMissingRemoteBootstrap = false;
            BpfM02InputResetDirtyFlags();
        }

        private void BpfM02InputResetDirtyFlags()
        {
            // 上一次房间留下的防抖标记不能让下次会话误发旧值。
            TexCore_M02InputValidationStep[] steps =
                FindObjectsOfType<TexCore_M02InputValidationStep>(true);
            for (int i = 0; i < steps.Length; i++)
            {
                steps[i]?.ClearPendingFormSync();
            }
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
