using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// 协议 v5 TexCore 业务桥接：
    ///   - Client 的业务点击/完成请求统一带 requestSeq/expectedStateVersion/操作类型；
    ///   - Host 通过 BpfCollaborationAuthority 校验、去重、执行原业务逻辑并广播权威状态；
    ///   - M02/M05–M11 的模块专用请求按 actionKey 分派给注册的模块适配器；
    ///   - 01 与范围外节点保留旧联机业务点击路径，不扩展。
    /// 单机（无会话）时拦截器返回 false，行为与改造前一致。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfTexCoreNetworkBridge : MonoBehaviour
    {
        private const string LogTag = "Bpf|TexCoreBridge";

        [Tooltip("兼容旧模式的镜像间隔（秒）；协议 v5 由运行时即时可靠广播。")]
        [SerializeField] private float mirrorInterval = 0.5f;

        [Tooltip("兼容旧模式的快照重试间隔（秒）。")]
        [SerializeField] private float snapshotRetryInterval = 2f;

        public static BpfTexCoreNetworkBridge Instance { get; private set; }

        /// <summary>诊断用：Host 放行执行（含代客户端执行）的业务点击次数。</summary>
        public static int ClickExecuted { get; private set; }

        /// <summary>诊断用：被拦截器拒绝的点击次数（占用冲突 / 阶段不符 / 题目不匹配）。</summary>
        public static int ClickRejected { get; private set; }

        /// <summary>
        /// Host 代客户端执行业务点击/模块请求时置位，避免占用表把代执行重入误拒。
        /// </summary>
        private static bool executingForClient;

        private float nextMirrorTime;
        private int stateEpoch;
        private int lastMirroredEpoch = -1;

        // Client 侧保留字段（自测与旧路径使用）；实际应用由 BpfCollaborationRuntime 负责。
        private bool hasRemoteTopicState;
        private BpfTopicStatePayload remoteTopicState;

        // Client 侧旧模式快照请求
        private bool snapshotRequested;
        private float nextSnapshotRequestTime;
        private int snapshotRequestCount;

        private float lastSwitchTime;
        private string lastSwitchTarget;
        private readonly Dictionary<int, float> lastStepRequestTimes = new Dictionary<int, float>();

        public static bool IsExecutingForClient => executingForClient;

        private void Awake()
        {
            Instance = this;
            TexCore_BusinessManager.ClickInterceptor = HandleClick;
            BpfNetLog.Info(LogTag, "interceptor_installed", "业务点击拦截器已安装（协议 v5）");
        }

        private void OnDestroy()
        {
            if (TexCore_BusinessManager.ClickInterceptor != null
                && TexCore_BusinessManager.ClickInterceptor.Equals((Func<GameObject, string, bool>)HandleClick))
            {
                TexCore_BusinessManager.ClickInterceptor = null;
            }

            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void Update()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.NetworkManager == null || !boot.NetworkManager.IsListening)
            {
                ResetSessionState();
                return;
            }

            if (boot.NetworkManager.IsHost)
            {
                // 协议 v5：由 BpfCollaborationRuntime 即时同步；仅运行时缺失时回退旧周期镜像。
                if (BpfCollaborationRuntime.Instance == null)
                {
                    MirrorTopicStateToClients();
                }
            }
            else
            {
                // 货架动态副本可能在步骤就绪前就收到描述，这里做有界重试。
                BpfRackAssemblyNetwork.Tick();
                if (BpfCollaborationRuntime.Instance == null)
                {
                    RequestLateJoinSnapshot(boot);
                    ApplyRemoteTopicStateLegacy();
                }
            }
        }

        private void ResetSessionState()
        {
            if (!hasRemoteTopicState && lastMirroredEpoch < 0 && !snapshotRequested
                && snapshotRequestCount == 0 && lastStepRequestTimes.Count == 0)
            {
                return;
            }

            hasRemoteTopicState = false;
            lastMirroredEpoch = -1;
            snapshotRequested = false;
            snapshotRequestCount = 0;
            lastSwitchTarget = null;
            lastStepRequestTimes.Clear();
        }

        // ------------------------------------------------------------ 点击拦截

        private bool HandleClick(GameObject interactionObj, string sceneName)
        {
            if (executingForClient)
            {
                ClickExecuted++;
                return false;
            }

            if (BpfStepAuthority.IsRemoteApplying)
            {
                return true; // 应用 Host 镜像期间不允许本地点击回声。
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.RoomService == null || !boot.RoomService.IsInRoom)
            {
                return false; // 单机：不拦
            }

            if (interactionObj == null)
            {
                return false;
            }

            NetworkManager manager = boot.NetworkManager;
            if (manager == null || !manager.IsListening)
            {
                return false;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "click_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，业务操作暂不可用（需先完成校准）");
                ClickRejected++;
                return true;
            }

            BpfObjectId id = BpfObjectIds.For(
                interactionObj, sceneName ?? SceneManager.GetActiveScene().name);

            if (manager.IsHost)
            {
                BpfObjectStateRegistry.TryGet(id, out BpfObjectState existing);
                if (existing.used && existing.ownerClientId != manager.LocalClientId)
                {
                    BpfNetLog.Warning(LogTag, "click_rejected",
                        "对象已被占用：" + id + "（占用者 clientId=" + existing.ownerClientId + "）");
                    ClickRejected++;
                    return true;
                }

                ClickExecuted++;
                BpfNetLog.Info(LogTag, "click_executed", "Host 执行业务点击：" + id);
                return false;
            }

            // Client：带协议 v5 字段发起请求，本地不执行。
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                string path = BpfStepAuthority.BuildPath(interactionObj.transform);
                if (!runtime.SendClientRequest(BpfOperationKind.BusinessClick,
                        interactionObj.name, id, string.Empty, string.Empty, path))
                {
                    BpfNetLog.Warning(LogTag, "request_failed", "发送点击请求失败：" + id);
                }
            }
            else
            {
                SendLegacyInteractionRequest(manager, interactionObj, id, "click");
            }

            PlayLocalClickFeedback();
            return true;
        }

        /// <summary>
        /// 步骤脚本在本地完成之前调用：把「这一步完成了」的请求交给 Host。
        /// 协议 v5 走 ModuleComplete（带 requestSeq/expectedStateVersion）。
        /// </summary>
        public static void SendStepCompletionRequest(GameObject reporter, string reason)
        {
            if (Instance == null || reporter == null)
            {
                return;
            }

            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsListening)
            {
                return;
            }

            if (!Instance.ConsumeStepRequestSlot(reporter))
            {
                return;
            }

            BpfObjectId id = BpfObjectIds.For(reporter);
            string path = BpfStepAuthority.BuildPath(reporter.transform);
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.SendClientRequest(BpfOperationKind.ModuleComplete,
                    reporter.name, id, reason ?? "step",
                    BpfCollabJson.FromPairs("reason", reason ?? "step", "reporter", reporter.name),
                    path);
            }
            else
            {
                Instance.SendLegacyInteractionRequest(manager, reporter, id, reason ?? "step");
            }

            PlayLocalClickFeedback();
        }

        private bool ConsumeStepRequestSlot(GameObject reporter)
        {
            int key = reporter.GetInstanceID();
            float last;
            if (lastStepRequestTimes.TryGetValue(key, out last) && Time.time - last < 0.6f)
            {
                return false;
            }

            lastStepRequestTimes[key] = Time.time;
            return true;
        }

        private void SendLegacyInteractionRequest(NetworkManager manager, GameObject target,
            BpfObjectId id, string reason)
        {
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            BpfInteractionRequestPayload payload = new BpfInteractionRequestPayload
            {
                clientId = manager.LocalClientId,
                id = id,
                nodeName = BpfCollabText.To64(BpfStepAuthority.ActiveNodeName()),
                topicName = BpfCollabText.To64(BpfStepAuthority.ActiveTopicName()),
                stepIndex = BpfStepAuthority.ActiveStepIndex(),
                targetPath = BpfCollabText.To512(
                    BpfStepAuthority.BuildPath(target != null ? target.transform : null)),
                requestSeq = BpfCollaborationRuntime.Instance != null
                    ? BpfCollaborationRuntime.Instance.NextClientRequestSeq()
                    : 0,
                expectedStateVersion = BpfCollaborationRuntime.Instance != null
                    ? BpfCollaborationRuntime.Instance.AppliedStateVersion
                    : 0,
                operation = (byte)BpfOperationKind.BusinessClick,
                actionKey = BpfCollabText.To64(target != null ? target.name : reason ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.InteractionRequest, writer, NetworkDelivery.Reliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "request_failed", e.Message);
            }
        }

        private static void PlayLocalClickFeedback()
        {
            TexCore_EventCenter.Broadcast<string>(TexCore_EventType.交互音频, "Click");
        }

        // ------------------------------------------------------------ Host 请求处理

        public static void HandleInteractionRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfInteractionRequestPayload payload);

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "request_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，拒绝 clientId=" + senderClientId
                    + " 的请求：" + payload.id);
                return;
            }

            if (payload.clientId != senderClientId)
            {
                BpfNetLog.Warning(LogTag, "request_identity_mismatch",
                    "载荷自报 clientId=" + payload.clientId + "，实际发送者=" + senderClientId
                    + "；以实际发送者为准");
            }

            BpfRequestEnvelope envelope = BpfRequestEnvelope.FromPayload(senderClientId, payload);
            BpfOperationKind operation = envelope.Operation;
            bool supportedNode = BpfCollaborationScope.IsSupportedNode(envelope.NodeName);

            if (!supportedNode && operation == BpfOperationKind.BusinessClick)
            {
                // 01/03/04：保留现有联机业务点击行为，不套用协作权威流程。
                HandleLegacyInteractionRequest(boot, senderClientId, payload, envelope);
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime == null)
            {
                if (Instance != null)
                {
                    Instance.HandleRequestWithoutRuntime(senderClientId, payload, envelope);
                }

                return;
            }

            // 先把 Host 本地面板变化纳入权威模型，再裁决新请求。
            runtime.SyncHostStateIfNeeded();

            PanelTopicBase activePanel = BpfStepAuthority.ResolveActiveTopicPanel();
            BpfRequestOutcome outcome = runtime.EvaluateHostClientRequest(envelope,
                req => ExecuteSupportedRequest(boot, req, payload, activePanel));

            if (!outcome.Accepted)
            {
                if (operation == BpfOperationKind.BusinessClick || operation == BpfOperationKind.ModuleComplete)
                {
                    ClickRejected++;
                }

                BpfNetLog.Warning(LogTag, "request_rejected",
                    "拒绝 clientId=" + senderClientId + " op=" + operation
                    + " key=" + envelope.ActionKey + "：" + outcome.Reason);
            }
            else
            {
                BpfNetLog.Info(LogTag, "request_accepted",
                    "接受 clientId=" + senderClientId + " op=" + operation
                    + " key=" + envelope.ActionKey + " v" + outcome.StateVersion
                    + (outcome.IsDuplicate ? " (duplicate)" : string.Empty));
            }
        }

        private static BpfAuthorityExecutionResult ExecuteSupportedRequest(
            BpfNetworkBootstrap boot, in BpfRequestEnvelope request,
            in BpfInteractionRequestPayload payload, PanelTopicBase activePanel)
        {
            BpfOperationKind operation = request.Operation;
            bool previousExecuting = executingForClient;
            executingForClient = true;
            try
            {
                switch (operation)
                {
                    case BpfOperationKind.FlowNavigate:
                        return BpfCollaborationFlowExecutor.Execute(request);
                    case BpfOperationKind.BusinessClick:
                        return ExecuteBusinessClick(request, payload, activePanel);
                    case BpfOperationKind.ChoiceSelect:
                        return ExecuteChoiceSelect(request, payload, activePanel);
                    case BpfOperationKind.ButtonSubmit:
                    case BpfOperationKind.TextInput:
                        return ExecutePanelInputOperation(request, payload, activePanel);
                    case BpfOperationKind.ModuleComplete:
                        return ExecuteModuleOrCompletion(request, payload, activePanel);
                    case BpfOperationKind.Grab:
                    case BpfOperationKind.Release:
                        return ExecuteClaimOperation(request);
                    case BpfOperationKind.Draw:
                    case BpfOperationKind.QrPaste:
                    case BpfOperationKind.Placement:
                    case BpfOperationKind.ModuleAction:
                        return ExecuteModuleOrReject(request);
                    default:
                        return BpfAuthorityExecutionResult.Reject("unsupported_operation");
                }
            }
            finally
            {
                executingForClient = previousExecuting;
            }
        }

        private static BpfAuthorityExecutionResult ExecuteBusinessClick(
            in BpfRequestEnvelope request, in BpfInteractionRequestPayload payload,
            PanelTopicBase activePanel)
        {
            BpfObjectStateRegistry.TryGet(payload.id, out BpfObjectState existing);
            if (existing.used && existing.ownerClientId != request.SenderClientId)
            {
                return BpfAuthorityExecutionResult.Reject("object_busy");
            }

            GameObject target = ResolveTarget(payload, activePanel);
            if (target == null)
            {
                return BpfAuthorityExecutionResult.Reject("target_missing");
            }

            BpfObjectStateRegistry.Set(payload.id, true, request.SenderClientId, existing.value + 1);
            try
            {
                IBpfNetworkStepReporter reporter = target.GetComponent<IBpfNetworkStepReporter>();
                if (reporter != null)
                {
                    reporter.ApplyRemoteCompletion(request.SenderClientId);
                }

                TexCore_BusinessManager.OnClick(target, payload.id.sceneName.ToString());
            }
            finally
            {
                // 一次性点击立即释放占用，其他成员之后仍可操作同一对象。
                BpfObjectStateRegistry.Set(payload.id, false, 0, existing.value + 1);
            }

            return BpfAuthorityExecutionResult.Ok(true, payload.id.ToString());
        }

        private static BpfAuthorityExecutionResult ExecuteChoiceSelect(
            in BpfRequestEnvelope request, in BpfInteractionRequestPayload payload,
            PanelTopicBase activePanel)
        {
            IBpfCollaborativeModule module = BpfCollaborationModuleRegistry.FindByActionKey(
                request.NodeName, request.ActionKey);
            if (module != null && TryInvokeModule(module, request, out BpfAuthorityExecutionResult moduleResult))
            {
                return moduleResult;
            }

            Panel_Select select = activePanel as Panel_Select;
            if (select != null && !string.IsNullOrEmpty(request.InputData))
            {
                // inputData 约定为扁平 JSON {"option":"选项对象名"}；未提供时用 target 定位。
                string optionName = BpfCollabJson.Get(request.InputData, "option", string.Empty);
                GameObject option = !string.IsNullOrEmpty(optionName)
                    ? FindInPanelSubtree(select, optionName, string.Empty)
                    : null;
                if (option == null)
                {
                    option = ResolveTarget(payload, activePanel);
                }

                if (option != null)
                {
                    select.OnClick(option);
                    return BpfAuthorityExecutionResult.Ok(true);
                }

                return BpfAuthorityExecutionResult.Reject("choice_option_missing");
            }

            GameObject fallback = ResolveTarget(payload, activePanel);
            if (fallback != null)
            {
                TexCore_BusinessManager.OnClick(fallback, payload.id.sceneName.ToString());
                return BpfAuthorityExecutionResult.Ok(true);
            }

            return BpfAuthorityExecutionResult.Reject("choice_target_missing");
        }

        private static BpfAuthorityExecutionResult ExecutePanelInputOperation(
            in BpfRequestEnvelope request, in BpfInteractionRequestPayload payload,
            PanelTopicBase activePanel)
        {
            IBpfCollaborativeModule module = BpfCollaborationModuleRegistry.FindByActionKey(
                request.NodeName, request.ActionKey);
            if (module != null && TryInvokeModule(module, request, out BpfAuthorityExecutionResult moduleResult))
            {
                return moduleResult;
            }

            Panel_Input input = activePanel as Panel_Input;
            if (input == null)
            {
                return BpfAuthorityExecutionResult.Reject("input_panel_missing");
            }

            string before = input.BuildFormValues() ?? string.Empty;
            if (!string.IsNullOrEmpty(request.InputData))
            {
                input.ApplyFormValues(request.InputData);
            }

            if (request.Operation == BpfOperationKind.TextInput)
            {
                bool formChanged = !string.Equals(before, input.BuildFormValues() ?? string.Empty,
                    StringComparison.Ordinal);
                return BpfAuthorityExecutionResult.Ok(formChanged);
            }

            GameObject confirm = ResolveTarget(payload, activePanel);
            if (confirm == null)
            {
                confirm = FindInPanelSubtree(input, "确定", string.Empty);
            }

            if (confirm == null)
            {
                return BpfAuthorityExecutionResult.Reject("submit_target_missing");
            }

            TexCore_BusinessManager.OnClick(confirm, payload.id.sceneName.ToString());
            return BpfAuthorityExecutionResult.Ok(true);
        }

        private static BpfAuthorityExecutionResult ExecuteModuleOrCompletion(
            in BpfRequestEnvelope request, in BpfInteractionRequestPayload payload,
            PanelTopicBase activePanel)
        {
            IBpfCollaborativeModule module = BpfCollaborationModuleRegistry.FindByActionKey(
                request.NodeName, request.ActionKey);
            if (module != null && TryInvokeModule(module, request, out BpfAuthorityExecutionResult moduleResult))
            {
                return moduleResult;
            }

            IBpfCollaborativeModule nodeModule = BpfCollaborationModuleRegistry.Find(
                request.NodeName, request.ActionKey);
            if (nodeModule != null &&
                TryInvokeModule(nodeModule, request, out BpfAuthorityExecutionResult directModule))
            {
                return directModule;
            }

            GameObject target = ResolveTarget(payload, activePanel);
            if (target == null && !string.IsNullOrEmpty(request.ActionKey))
            {
                target = FindObjectByName(request.ActionKey);
            }

            if (target == null)
            {
                return BpfAuthorityExecutionResult.Reject("completion_target_missing");
            }

            // M08 螺丝必须按 1→8 顺序由 Host 权威推进：即使迟到请求指向
            // 后续螺丝，也由螺丝序列校验后拒绝，而不是直接完成放置步骤。
            if (string.Equals(request.NodeName, BpfCollaborationScope.M08, StringComparison.Ordinal))
            {
                TexCore_0809M08ScrewSequence screwSequence =
                    UnityEngine.Object.FindObjectOfType<TexCore_0809M08ScrewSequence>(true);
                int screwIndex;
                if (screwSequence != null &&
                    screwSequence.TryGetCollaborationScrewIndex(target, out screwIndex))
                {
                    string screwError;
                    if (!screwSequence.TryHandleCollaborationCompleteScrew(screwIndex, out screwError))
                    {
                        return BpfAuthorityExecutionResult.Reject(screwError ?? "screw_rejected");
                    }

                    return BpfAuthorityExecutionResult.Ok(true, "screw:" + screwIndex);
                }
            }

            BpfObjectStateRegistry.TryGet(payload.id, out BpfObjectState existing);
            BpfObjectStateRegistry.Set(payload.id, true, request.SenderClientId, existing.value + 1);
            try
            {
                IBpfNetworkStepReporter reporter = target.GetComponent<IBpfNetworkStepReporter>();
                if (reporter != null)
                {
                    reporter.ApplyRemoteCompletion(request.SenderClientId);
                }

                TexCore_BusinessManager.OnClick(target, payload.id.sceneName.ToString());
            }
            finally
            {
                BpfObjectStateRegistry.Set(payload.id, false, 0, existing.value + 1);
            }

            return BpfAuthorityExecutionResult.Ok(true, target.name);
        }

        private static BpfAuthorityExecutionResult ExecuteModuleOrReject(in BpfRequestEnvelope request)
        {
            IBpfCollaborativeModule module = BpfCollaborationModuleRegistry.FindByActionKey(
                request.NodeName, request.ActionKey);
            if (module == null)
            {
                return BpfAuthorityExecutionResult.Reject("module_not_found");
            }

            if (TryInvokeModule(module, request, out BpfAuthorityExecutionResult result))
            {
                return result;
            }

            return BpfAuthorityExecutionResult.Reject("module_did_not_handle_request");
        }

        private static bool TryInvokeModule(IBpfCollaborativeModule module, in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult result)
        {
            try
            {
                bool handled = module.TryHandleAuthorityRequest(request, out result);
                return handled;
            }
            catch (Exception e)
            {
                result = BpfAuthorityExecutionResult.Reject("module_exception:" + e.Message);
                return true;
            }
        }

        private static BpfAuthorityExecutionResult ExecuteClaimOperation(in BpfRequestEnvelope request)
        {
            BpfCollaborationAuthority authority = BpfCollaborationRuntime.Instance != null
                ? BpfCollaborationRuntime.Instance.Authority
                : null;
            if (authority == null)
            {
                return BpfAuthorityExecutionResult.Reject("authority_missing");
            }

            string key = request.ObjectId.ToString();
            if (string.IsNullOrEmpty(key))
            {
                key = request.ActionKey ?? string.Empty;
            }

            if (request.Operation == BpfOperationKind.Grab)
            {
                ulong owner;
                if (!authority.Claims.TryAcquire(key, request.SenderClientId, out owner))
                {
                    return BpfAuthorityExecutionResult.Reject("object_held_by_" + owner);
                }

                BpfObjectStateRegistry.TryGet(request.ObjectId, out BpfObjectState existing);
                BpfObjectStateRegistry.Set(request.ObjectId, true, request.SenderClientId, existing.value + 1);
                return BpfAuthorityExecutionResult.Ok(true, key);
            }

            if (!authority.Claims.Release(key, request.SenderClientId))
            {
                return BpfAuthorityExecutionResult.Reject("not_claim_owner");
            }

            BpfObjectStateRegistry.TryGet(request.ObjectId, out BpfObjectState released);
            BpfObjectStateRegistry.Set(request.ObjectId, false, 0, released.value + 1);
            return BpfAuthorityExecutionResult.Ok(true, key);
        }

        // ------------------------------------------------------------ 旧路径（01 等）

        private static void HandleLegacyInteractionRequest(BpfNetworkBootstrap boot, ulong senderClientId,
            in BpfInteractionRequestPayload payload, in BpfRequestEnvelope envelope)
        {
            PanelTopicBase activePanel = BpfStepAuthority.ResolveActiveTopicPanel();
            string activeTopic = activePanel != null && activePanel.datas != null
                ? activePanel.datas.name
                : string.Empty;
            if (!string.IsNullOrEmpty(envelope.TopicName) && !string.IsNullOrEmpty(activeTopic)
                && envelope.TopicName != activeTopic)
            {
                BpfNetLog.Warning(LogTag, "request_stale_topic",
                    "拒绝来自旧题目的请求：请求题目=" + envelope.TopicName + " 当前题目=" + activeTopic);
                ClickRejected++;
                return;
            }

            if (BpfObjectStateRegistry.TryGet(payload.id, out BpfObjectState existing) && existing.used)
            {
                BpfNetLog.Warning(LogTag, "request_rejected",
                    "对象已占用，拒绝 clientId=" + senderClientId + " 的点击：" + payload.id);
                return;
            }

            GameObject target = ResolveTarget(payload, activePanel);
            if (target == null)
            {
                BpfNetLog.Warning(LogTag, "target_missing",
                    "Host 找不到点击目标：" + payload.id + "（path=" + payload.targetPath + "）");
                return;
            }

            BpfObjectStateRegistry.Set(payload.id, true, senderClientId, existing.value + 1);
            IBpfNetworkStepReporter reporter = target.GetComponent<IBpfNetworkStepReporter>();
            if (reporter != null)
            {
                reporter.ApplyRemoteCompletion(senderClientId);
            }

            bool previousExecuting = executingForClient;
            executingForClient = true;
            try
            {
                TexCore_BusinessManager.OnClick(target, payload.id.sceneName.ToString());
            }
            finally
            {
                executingForClient = previousExecuting;
                BpfObjectStateRegistry.Set(payload.id, false, 0, existing.value + 1);
            }

            BpfNetLog.Info(LogTag, "request_executed",
                "Host 代 clientId=" + senderClientId + " 执行（旧路径）：" + payload.id);
        }

        /// <summary>运行时缺失时的最小权威执行回退（仅单元测试/极端初始化顺序）。</summary>
        private void HandleRequestWithoutRuntime(ulong senderClientId,
            in BpfInteractionRequestPayload payload, in BpfRequestEnvelope envelope)
        {
            PanelTopicBase activePanel = BpfStepAuthority.ResolveActiveTopicPanel();
            executingForClient = true;
            try
            {
                ExecuteSupportedRequest(BpfNetworkBootstrap.Instance, envelope, payload, activePanel);
            }
            finally
            {
                executingForClient = false;
            }

            MirrorTopicStateToClients();
        }

        /// <summary>
        /// Host 侧目标定位：活动题目子树内路径/名字 → 全局路径 → 全局名字。
        /// </summary>
        private static GameObject ResolveTarget(
            BpfInteractionRequestPayload payload, PanelTopicBase activePanel)
        {
            string name = payload.id.objectName.ToString();
            string path = payload.targetPath.ToString();
            if (string.IsNullOrEmpty(path))
            {
                path = payload.id.path.ToString();
            }

            GameObject scoped = FindInPanelSubtree(activePanel, name, path);
            if (scoped != null)
            {
                return scoped;
            }

            GameObject byPath = BpfStepAuthority.ResolveByPath(path);
            if (byPath != null && byPath.activeInHierarchy)
            {
                return byPath;
            }

            return FindObjectByName(name);
        }

        private static GameObject FindInPanelSubtree(
            PanelTopicBase panel, string name, string path)
        {
            if (panel == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            Transform[] all = panel.GetComponentsInChildren<Transform>(true);
            GameObject byName = null;
            foreach (Transform candidate in all)
            {
                if (candidate.name != name)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(path) && BpfStepAuthority.BuildPath(candidate) == path)
                {
                    return candidate.gameObject;
                }

                if (byName == null)
                {
                    byName = candidate.gameObject;
                }
            }

            return byName;
        }

        // ------------------------------------------------------------ Client 接收

        public static void HandleTopicState(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfTopicStatePayload payload);

            if (Instance == null)
            {
                return;
            }

            if (payload.stateVersion > 0)
            {
                if (payload.stateVersion < Instance.lastMirroredEpoch)
                {
                    return;
                }

                Instance.lastMirroredEpoch = payload.stateVersion;
            }
            else
            {
                if (payload.epoch < Instance.lastMirroredEpoch)
                {
                    return;
                }

                Instance.lastMirroredEpoch = payload.epoch;
            }

            Instance.remoteTopicState = payload;
            Instance.hasRemoteTopicState = true;

            if (BpfCollaborationRuntime.Instance != null)
            {
                BpfCollaborationRuntime.Instance.HandleTopicStatePayload(payload);
            }
        }

        public static void HandleCollaborationState(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfCollaborationStatePayload payload);
            if (BpfCollaborationRuntime.Instance != null)
            {
                BpfCollaborationRuntime.Instance.HandleCollaborationStatePayload(payload);
            }
        }

        public static void HandleBusinessResult(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfBusinessResultPayload payload);
            if (BpfCollaborationRuntime.Instance != null)
            {
                BpfCollaborationRuntime.Instance.HandleBusinessResultPayload(payload);
            }
            else if (Instance != null)
            {
                BpfNetLog.Info(LogTag, "business_result",
                    "seq=" + payload.requestSeq + " accepted=" + payload.accepted
                    + " v" + payload.stateVersion + " reason=" + payload.reason);
            }
        }

        // ------------------------------------------------------------ 旧镜像/快照回退

        private void MirrorTopicStateToClients()
        {
            if (Time.time < nextMirrorTime)
            {
                return;
            }

            nextMirrorTime = Time.time + mirrorInterval;
            SendTopicStateToAllFallback();
        }

        private void SendTopicStateToAllFallback()
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            if (BpfCollaborationRuntime.Instance != null)
            {
                BpfCollaborationRuntime.Instance.BroadcastTopicState(false);
                return;
            }

            PanelTopicBase panel = BpfStepAuthority.ResolveActiveTopicPanel();
            BpfTopicStatePayload payload = new BpfTopicStatePayload
            {
                epoch = ++stateEpoch,
                stepIndex = panel != null ? panel.stepIndex : 0,
                haveScore = panel != null ? panel.haveScore : 0,
                errorNum = panel != null ? panel.errorNum : 0,
                isSubmit = panel != null && panel.isSubmit,
                topicName = BpfCollabText.To64(panel != null && panel.datas != null ? panel.datas.name : string.Empty),
                nodeName = BpfCollabText.To64(panel != null && panel.controlPlane != null &&
                    panel.controlPlane.datas != null ? panel.controlPlane.datas.name : string.Empty),
                selection = BpfCollabText.To512(panel != null ? panel.BuildSelectionState() : string.Empty),
                stateVersion = 0,
                isSnapshot = false,
                formValues = BpfCollabText.To512(panel != null ? panel.BuildFormValues() : string.Empty),
                specialState = BpfCollabText.To4096(panel != null ? panel.BuildSpecialState() : string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessageToAll(
                        BpfNetMessage.TopicState, writer, NetworkDelivery.Reliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "mirror_failed", e.Message);
            }
        }

        private void ApplyRemoteTopicStateLegacy()
        {
            if (!hasRemoteTopicState)
            {
                return;
            }

            string remoteTopic = remoteTopicState.topicName.ToString();
            PanelTopicBase panel = BpfStepAuthority.ResolveActiveTopicPanel();
            bool topicMismatch = panel != null && panel.datas != null
                && !string.IsNullOrEmpty(remoteTopic) && panel.datas.name != remoteTopic;

            if (panel == null || topicMismatch)
            {
                BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
                if (runtime != null)
                {
                    runtime.TrySwitchRemoteFlow(remoteTopicState.nodeName.ToString(), remoteTopic);
                }

                return;
            }

            panel.ApplyNetworkState(
                remoteTopicState.stepIndex,
                remoteTopicState.haveScore,
                remoteTopicState.errorNum,
                remoteTopicState.isSubmit,
                remoteTopicState.selection.ToString(),
                remoteTopicState.formValues.ToString(),
                remoteTopicState.specialState.ToString());
        }

        private void RequestLateJoinSnapshot(BpfNetworkBootstrap boot)
        {
            if (snapshotRequested || hasRemoteTopicState)
            {
                return;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            if (Time.time < nextSnapshotRequestTime)
            {
                return;
            }

            nextSnapshotRequestTime = Time.time + snapshotRetryInterval;
            if (snapshotRequestCount >= 5)
            {
                snapshotRequested = true;
                return;
            }

            snapshotRequestCount++;

            NetworkManager manager = boot.NetworkManager;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(32, Allocator.Temp))
                {
                    writer.WriteValueSafe(manager.LocalClientId);
                    writer.WriteValueSafe(0);
                    writer.WriteValueSafe(false);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.SessionSnapshotRequest, writer,
                        NetworkDelivery.Reliable);
                }

                BpfNetLog.Info(LogTag, "snapshot_requested",
                    "已请求会话快照（第 " + snapshotRequestCount + " 次）");
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_request_failed", e.Message);
            }
        }

        /// <summary>
        /// Host 收到晚加入/重连快照请求：
        /// 固定顺序 TopicState(snapshot) → CollaborationState 分片 → RackSnapshot
        /// → ObjectSnapshot → InteractiveSnapshot。
        /// </summary>
        public static void HandleSnapshotRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong reportedClientId);
            int lastAppliedVersion = 0;
            bool isReconnect = false;
            if (reader.Length - reader.Position >= 5)
            {
                reader.ReadValueSafe(out lastAppliedVersion);
                reader.ReadValueSafe(out isReconnect);
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            if (reportedClientId != senderClientId)
            {
                BpfNetLog.Warning(LogTag, "snapshot_identity_mismatch",
                    "快照请求自报 clientId=" + reportedClientId + "，实际发送者=" + senderClientId);
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.HandleClientSnapshotRequest(senderClientId, lastAppliedVersion, isReconnect);
            }
            else if (Instance != null)
            {
                Instance.SendTopicStateToAllFallback();
                Instance.SendSnapshotTo(senderClientId);
            }

            BpfRackAssemblyNetwork.SendSnapshotTo(senderClientId);
            if (runtime != null && Instance != null)
            {
                Instance.SendSnapshotTo(senderClientId);
            }

            BpfInteractiveRegistry.SendSnapshotTo(senderClientId);

            BpfNetLog.Info(LogTag, "snapshot_served",
                "已响应 clientId=" + senderClientId + " 的完整快照请求（reconnect=" + isReconnect + "）");
        }

        public void SendSnapshotTo(ulong clientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance.NetworkManager;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
            {
                return;
            }

            List<BpfObjectState> snapshot = BpfObjectStateRegistry.Snapshot();
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp))
                {
                    writer.WriteValueSafe(snapshot.Count);
                    writer.WriteValueSafe(stateEpoch);
                    foreach (BpfObjectState state in snapshot)
                    {
                        writer.WriteNetworkSerializable(state);
                    }

                    messaging.SendNamedMessage(
                        BpfNetMessage.ObjectSnapshot, clientId, writer, NetworkDelivery.Reliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_failed", e.Message);
            }
        }

        public static void HandleObjectSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out int count);
            reader.ReadValueSafe(out int epoch);

            List<BpfObjectState> states = new List<BpfObjectState>();
            for (int i = 0; i < count; i++)
            {
                reader.ReadNetworkSerializable(out BpfObjectState state);
                states.Add(state);
            }

            BpfObjectStateRegistry.ApplySnapshot(states);
            BpfNetLog.Info(LogTag, "snapshot_applied",
                "已补齐 " + states.Count + " 条对象状态（epoch=" + epoch + "）");
        }

        private static GameObject FindObjectByName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            GameObject[] all = UnityEngine.Object.FindObjectsOfType<GameObject>(true);
            foreach (GameObject candidate in all)
            {
                if (candidate.name == name)
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
