using System;
using System.Collections.Generic;
using Bpf.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MRAdaptiveTraining
{
    /// <summary>
    /// 将自适应训练接入 M02 服务器系统安装完整流程的适配层。
    ///
    /// 职责：
    /// - M02 开始时显示学生编号开始界面，校验非空并调用 BeginTraining；
    /// - 从 M02 引导/步骤报告器读取状态，只在 END 完成步骤触发一次 CompleteAttempt；
    /// - 监听 3 个输入校验步骤与 IP 配置步骤的明确错误入口，缺口径时保持“待核实”；
    /// - 执行训练安排前先由 M02 引导完成整项完整重置，重置成功后才 BeginNextAttempt；
    /// - 结果页提供重试保存、执行安排、本机记录查看与 CSV 导出。
    ///
    /// 首期不接多人共享训练：检测到联机会话时保持被动，不改写原 M02 流程。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class M02AdaptiveTrainingAdapter : MonoBehaviour
    {
        public AdaptiveTrainingController controller;
        public TexCore_M02ServerInstallBootstrap bootstrap;

        private NodePanelBase cachedM02Node;
        private AdaptiveTrainingController boundController;
        private TexCore_M02ServerInstallBootstrap boundBootstrap;
        private bool hooksInitialized;
        private readonly List<TexCore_M02InputValidationStep> subscribedValidationSteps =
            new List<TexCore_M02InputValidationStep>();
        private TexCore_M02IpConfigurationStep subscribedIpStep;
        private TexCore_M02TrainingCompletionStep subscribedCompletionStep;

        private bool eventsRegistered;
        private bool flowDirty = true;
        private bool uiDirty = true;
        private bool m02NodeActive;
        private bool trainingActive;
        private bool awaitingStudentId;
        private bool passiveForSharedSession;
        private bool completionHandled;
        private bool decisionDispatched;
        private bool teacherReviewPending;
        private bool continueForwarded;
        private bool recordsPanelOpen;
        private bool resetFailed;
        private string studentIdDraft = string.Empty;
        private string recordsExportMessage = string.Empty;
        private string lastExportedCsvPath;
        private List<AttemptRecord> cachedRecords;
        private int cachedInvalidRecordCount;
        private M02TrainingPanel panel;

        public bool IsTrainingActive => trainingActive;
        public bool IsAwaitingStudentId => awaitingStudentId;
        public bool IsPassiveForSharedSession => passiveForSharedSession;
        public bool IsErrorTrackingCoverageComplete { get; private set; }
        public bool IsResetFailed => resetFailed;
        public bool IsTeacherReviewPending => teacherReviewPending;
        public bool IsDecisionDispatched => decisionDispatched;
        public bool IsContinueForwarded => continueForwarded;
        public bool IsRecordsPanelOpen => recordsPanelOpen;
        public bool IsRecordedAsDemoPolicy =>
            controller != null && controller.policy != null && controller.policy.rules != null &&
            !controller.policy.rules.teacherConfirmedForTask;
        public string StartValidationError { get; private set; }
        public string ActionError { get; private set; }
        public string StatusMessage { get; private set; }
        public string LastExportedCsvPath => lastExportedCsvPath;
        public string RecordsExportMessage => recordsExportMessage;
        public int SubscribedValidationHookCount => subscribedValidationSteps.Count;
        public bool HasIpValidationHook => subscribedIpStep != null;
        public bool HasCompletionHook => subscribedCompletionStep != null;

        private void Awake()
        {
            EnsureReferences();
            BindControllerEvents();
            RegisterFlowEvents();
        }

        private void OnEnable()
        {
            EnsureReferences();
            BindControllerEvents();
            RegisterFlowEvents();
            flowDirty = true;
            uiDirty = true;
        }

        private void Start()
        {
            RefreshNow();
        }

        private void OnDisable()
        {
            UnregisterFlowEvents();
            if (panel != null) panel.HideAll();
        }

        private void OnDestroy()
        {
            UnregisterFlowEvents();
            UnbindControllerEvents();
            UnbindBootstrapHooks();
            if (panel != null)
            {
                Destroy(panel.gameObject);
                panel = null;
            }

            if (bootstrap != null)
            {
                bootstrap.SetTrainingGateLocked(false);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(false);
            }
        }

        private void Update()
        {
            EnsureReferences();
            BindControllerEvents();
            if (flowDirty || CachedNodeLost())
            {
                RefreshM02Presence();
            }

            RefreshBootstrapHooks();
            EnsureInteractiveModeAndGate();
            if (uiDirty)
            {
                uiDirty = false;
                RefreshUi();
            }
        }

        private void OnApplicationPause(bool paused)
        {
            // 控制器自身已把应用暂停记为交互问题；适配层不把它当作学习错误。
        }

        // ------------------------------------------------------------ 对外/验证入口

        public void RefreshNow()
        {
            EnsureReferences();
            BindControllerEvents();
            RefreshM02Presence();
            RefreshBootstrapHooks();
            EnsureInteractiveModeAndGate();
            uiDirty = false;
            RefreshUi();
        }

        /// <summary>开始界面点击“开始训练”或测试调用：校验学生编号并启动训练会话。</summary>
        public bool TrySubmitStudentId(string rawStudentId)
        {
            EnsureReferences();
            BindControllerEvents();
            RefreshM02Presence();
            RefreshBootstrapHooks();
            studentIdDraft = rawStudentId ?? string.Empty;

            if (!m02NodeActive)
            {
                StartValidationError = "请先进入 M02 服务器系统安装模块。";
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            if (IsSharedSessionActive())
            {
                passiveForSharedSession = true;
                StartValidationError = "多人共享会话首期不接入自适应训练。";
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            if (!awaitingStudentId && trainingActive)
            {
                StartValidationError = "当前训练已经开始。";
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            if (!M02StudentIdRules.TryValidate(rawStudentId, out string studentId, out string error))
            {
                StartValidationError = error;
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            if (controller == null)
            {
                StartValidationError = "训练控制器未连接，无法开始训练。";
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            RefreshBootstrapHooks();
            UpdateErrorTrackingCoverage();
            controller.errorTrackingAvailable = IsErrorTrackingCoverageComplete;
            if (!controller.BeginTraining(studentId))
            {
                StartValidationError = controller.LastError ?? "无法开始训练。";
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            studentIdDraft = studentId;
            StartValidationError = string.Empty;
            ActionError = string.Empty;
            StatusMessage = "训练已开始，请按原 M02 流程完成全部必要步骤。";
            awaitingStudentId = false;
            trainingActive = true;
            completionHandled = false;
            decisionDispatched = false;
            teacherReviewPending = false;
            continueForwarded = false;
            resetFailed = false;
            recordsPanelOpen = false;
            if (bootstrap != null)
            {
                bootstrap.SetTrainingGateLocked(false);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(true);
            }

            uiDirty = true;
            RefreshUiIfPlaying();
            return true;
        }

        public bool TryRetrySave()
        {
            EnsureReferences();
            BindControllerEvents();
            if (controller == null) return false;
            controller.RetrySave();
            if (controller.HasUnsavedRecord)
            {
                ActionError = controller.LastError ?? "记录保存失败，请解决文件写入问题后重试。";
            }
            else
            {
                ActionError = string.Empty;
            }

            uiDirty = true;
            RefreshUiIfPlaying();
            return !controller.HasUnsavedRecord;
        }

        /// <summary>结果页点击“执行安排”：保存失败或已执行时不会触发安排。</summary>
        public bool TryApplyDecision()
        {
            EnsureReferences();
            BindControllerEvents();
            if (controller == null || controller.LastRecord == null || controller.HasActiveAttempt ||
                controller.HasUnsavedRecord || decisionDispatched)
            {
                if (controller != null && controller.HasUnsavedRecord)
                {
                    ActionError = "记录保存失败，训练安排已阻止。请先重试保存。";
                }
                else if (decisionDispatched)
                {
                    ActionError = "该结果已经执行，不能重复执行。";
                }
                else
                {
                    ActionError = "当前没有可执行的新训练结果。";
                }

                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            decisionDispatched = true;
            controller.ApplyDecision();
            if (!string.IsNullOrEmpty(controller.LastError))
            {
                decisionDispatched = false;
                ActionError = controller.LastError;
                uiDirty = true;
                RefreshUiIfPlaying();
                return false;
            }

            bool succeeded = string.IsNullOrEmpty(ActionError) && !resetFailed;
            uiDirty = true;
            RefreshUiIfPlaying();
            return succeeded;
        }

        public void OpenRecordsPanel()
        {
            recordsPanelOpen = true;
            recordsExportMessage = string.Empty;
            RefreshRecordsCache();
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        public void CloseRecordsPanel()
        {
            recordsPanelOpen = false;
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        public void RefreshRecordsFromUi()
        {
            recordsExportMessage = string.Empty;
            RefreshRecordsCache();
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        public string ExportRecordsCsv()
        {
            EnsureReferences();
            BindControllerEvents();
            if (controller == null) return null;
            string path = controller.ExportCsv();
            if (string.IsNullOrEmpty(path))
            {
                recordsExportMessage = "导出失败：" + (controller.LastError ?? "未知错误");
            }
            else
            {
                lastExportedCsvPath = path;
                recordsExportMessage = "已导出：" + path;
            }

            uiDirty = true;
            RefreshUiIfPlaying();
            return path;
        }

        public bool RefreshFromUi()
        {
            RefreshNow();
            return m02NodeActive;
        }

        // ------------------------------------------------------------ 生命周期/绑定

        private void EnsureReferences()
        {
            if (controller == null) controller = GetComponent<AdaptiveTrainingController>();
            if (controller == null && Application.isPlaying)
            {
                controller = gameObject.AddComponent<AdaptiveTrainingController>();
                controller.taskId = M02TrainingContract.TaskId;
                if (controller.policy == null)
                {
                    controller.policy = Resources.Load<TrainingPolicyAsset>(
                        M02TrainingContract.PolicyResourcePath);
                }
            }

            if (bootstrap == null || bootstrap.gameObject.scene != gameObject.scene)
            {
                bootstrap = FindSceneComponent<TexCore_M02ServerInstallBootstrap>();
            }
        }

        private void BindControllerEvents()
        {
            if (controller == null || boundController == controller) return;
            UnbindControllerEvents();
            boundController = controller;
            controller.onRepeatRequested.AddListener(HandleRepeatRequested);
            controller.onContinueRequested.AddListener(HandleContinueRequested);
            controller.onTeacherReviewRequested.AddListener(HandleTeacherReviewRequested);
            controller.onResultReady.AddListener(HandleResultReady);
        }

        private void UnbindControllerEvents()
        {
            if (boundController == null) return;
            boundController.onRepeatRequested.RemoveListener(HandleRepeatRequested);
            boundController.onContinueRequested.RemoveListener(HandleContinueRequested);
            boundController.onTeacherReviewRequested.RemoveListener(HandleTeacherReviewRequested);
            boundController.onResultReady.RemoveListener(HandleResultReady);
            boundController = null;
        }

        private void RegisterFlowEvents()
        {
            if (eventsRegistered) return;
            try
            {
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.更新节点, OnNodeChanged);
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.更新题目, OnTopicChanged);
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.完成题目, OnTopicCompleted);
            }
            catch (Exception)
            {
                // Event table may not be initialized during editor-only tests.
            }

            eventsRegistered = true;
        }

        private void UnregisterFlowEvents()
        {
            if (!eventsRegistered) return;
            TryRemoveFlowListener(TexCore_EventType.更新节点, OnNodeChanged);
            TryRemoveFlowListener(TexCore_EventType.更新题目, OnTopicChanged);
            TryRemoveFlowListener(TexCore_EventType.完成题目, OnTopicCompleted);
            eventsRegistered = false;
        }

        private void TryRemoveFlowListener(TexCore_EventType eventType, CallBack<string> handler)
        {
            try
            {
                TexCore_EventCenter.RemoveListener<string>(eventType, handler);
            }
            catch (Exception)
            {
                // Another scene component may have cleared the shared event table.
            }
        }

        private void OnNodeChanged(string nodeName)
        {
            flowDirty = true;
            uiDirty = true;
            EnsureReferences();
            if (bootstrap != null && nodeName == M02TrainingContract.NodeName &&
                !trainingActive && !IsSharedSessionActive())
            {
                bootstrap.SetTrainingGateLocked(true);
            }
        }

        private void OnTopicChanged(string _)
        {
            flowDirty = true;
            EnsureReferences();
            if (bootstrap != null && m02NodeActive && awaitingStudentId && !trainingActive &&
                !IsSharedSessionActive())
            {
                bootstrap.SetTrainingGateLocked(true);
            }
        }

        private void OnTopicCompleted(string _)
        {
            flowDirty = true;
        }

        private void RefreshBootstrapHooks()
        {
            if (bootstrap == null)
            {
                if (boundBootstrap != null) UnbindBootstrapHooks();
                return;
            }

            if (!bootstrap.IsConfigured)
            {
                if (boundBootstrap != bootstrap) UnbindBootstrapHooks();
                return;
            }

            if (boundBootstrap != bootstrap || !hooksInitialized ||
                subscribedIpStep != bootstrap.IpStep ||
                subscribedCompletionStep != bootstrap.CompletionStep ||
                CountValidationSteps(bootstrap) != subscribedValidationSteps.Count)
            {
                BindBootstrapHooks();
            }
        }

        private void BindBootstrapHooks()
        {
            UnbindBootstrapHooks();
            boundBootstrap = bootstrap;
            hooksInitialized = true;
            if (bootstrap == null) return;

            IReadOnlyList<TexCore_InteracterBase> reporters = bootstrap.InstallReporters;
            if (reporters != null)
            {
                for (int index = 0; index < reporters.Count; index++)
                {
                    TexCore_M02InputValidationStep validation = reporters[index] as TexCore_M02InputValidationStep;
                    if (validation == null) continue;
                    validation.ValidationRejected -= HandleValidationRejected;
                    validation.ValidationRejected += HandleValidationRejected;
                    subscribedValidationSteps.Add(validation);
                }
            }

            if (bootstrap.IpStep != null)
            {
                bootstrap.IpStep.ValidationRejected -= HandleValidationRejected;
                bootstrap.IpStep.ValidationRejected += HandleValidationRejected;
                subscribedIpStep = bootstrap.IpStep;
            }

            if (bootstrap.CompletionStep != null)
            {
                bootstrap.CompletionStep.CompletedByUser -= HandleCompletionStepCompleted;
                bootstrap.CompletionStep.CompletedByUser += HandleCompletionStepCompleted;
                subscribedCompletionStep = bootstrap.CompletionStep;
            }

            UpdateErrorTrackingCoverage();
            uiDirty = true;
        }

        private void UnbindBootstrapHooks()
        {
            for (int index = 0; index < subscribedValidationSteps.Count; index++)
            {
                if (subscribedValidationSteps[index] != null)
                {
                    subscribedValidationSteps[index].ValidationRejected -= HandleValidationRejected;
                }
            }

            if (subscribedIpStep != null) subscribedIpStep.ValidationRejected -= HandleValidationRejected;
            if (subscribedCompletionStep != null)
            {
                subscribedCompletionStep.CompletedByUser -= HandleCompletionStepCompleted;
            }

            subscribedValidationSteps.Clear();
            subscribedIpStep = null;
            subscribedCompletionStep = null;
            boundBootstrap = null;
            hooksInitialized = false;
        }

        private static int CountValidationSteps(TexCore_M02ServerInstallBootstrap target)
        {
            if (target == null || target.InstallReporters == null) return 0;
            int count = 0;
            IReadOnlyList<TexCore_InteracterBase> reporters = target.InstallReporters;
            for (int index = 0; index < reporters.Count; index++)
            {
                if (reporters[index] is TexCore_M02InputValidationStep) count++;
            }

            return count;
        }

        private void UpdateErrorTrackingCoverage()
        {
            IsErrorTrackingCoverageComplete = ComputeErrorTrackingCoverage();
            if (controller != null) controller.errorTrackingAvailable = IsErrorTrackingCoverageComplete;
        }

        /// <summary>
        /// 审计口径：3 个不同模式的输入校验步骤 + IP 配置步骤都已绑定并挂接拒绝事件，
        /// 且 U盘/27 安装步骤/IP/完成步骤绑定完整，才允许启用 errorTrackingAvailable。
        /// </summary>
        public bool ComputeErrorTrackingCoverage()
        {
            if (bootstrap == null || !bootstrap.HasCompleteBindings) return false;
            IReadOnlyList<TexCore_InteracterBase> reporters = bootstrap.InstallReporters;
            if (reporters == null || reporters.Count != 27) return false;
            HashSet<M02InputValidationMode> modes = new HashSet<M02InputValidationMode>();
            int validationCount = 0;
            for (int index = 0; index < reporters.Count; index++)
            {
                TexCore_M02InputValidationStep validation = reporters[index] as TexCore_M02InputValidationStep;
                if (validation == null) continue;
                validationCount++;
                modes.Add(validation.Mode);
                if (!subscribedValidationSteps.Contains(validation)) return false;
            }

            if (validationCount != M02TrainingErrorCodes.ExpectedInputValidationModes) return false;
            if (modes.Count != M02TrainingErrorCodes.ExpectedInputValidationModes) return false;
            if (bootstrap.IpStep == null || subscribedIpStep != bootstrap.IpStep) return false;
            if (bootstrap.CompletionStep == null || subscribedCompletionStep != bootstrap.CompletionStep) return false;
            return true;
        }

        // ------------------------------------------------------------ M02 状态

        private void RefreshM02Presence()
        {
            NodePanelBase activeNode = FindActiveM02Node(false);
            bool active = activeNode != null;
            if (active && !m02NodeActive)
            {
                m02NodeActive = true;
                EnterM02();
            }
            else if (!active && m02NodeActive)
            {
                m02NodeActive = false;
                ExitM02();
            }

            flowDirty = false;
        }

        private bool CachedNodeLost()
        {
            return m02NodeActive && (cachedM02Node == null || !IsM02Node(cachedM02Node, false));
        }

        private void EnterM02()
        {
            StartValidationError = string.Empty;
            ActionError = string.Empty;
            StatusMessage = string.Empty;
            recordsPanelOpen = false;
            recordsExportMessage = string.Empty;
            cachedRecords = null;
            completionHandled = false;
            decisionDispatched = false;
            teacherReviewPending = false;
            continueForwarded = false;
            resetFailed = false;
            trainingActive = false;
            awaitingStudentId = false;
            passiveForSharedSession = false;

            if (IsSharedSessionActive())
            {
                passiveForSharedSession = true;
                if (bootstrap != null)
                {
                    bootstrap.SetTrainingGateLocked(false);
                    if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(false);
                }

                uiDirty = true;
                return;
            }

            if (controller != null && controller.HasActiveAttempt)
            {
                controller.AbortTraining("重新进入 M02 模块");
            }

            awaitingStudentId = true;
            if (bootstrap != null)
            {
                bootstrap.SetTrainingGateLocked(true);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(true);
            }

            uiDirty = true;
        }

        private void ExitM02()
        {
            if (controller != null)
            {
                if (controller.HasActiveAttempt)
                {
                    controller.AbortTraining("离开 M02 服务器系统安装模块");
                }
                else if (controller.HasUnsavedRecord)
                {
                    controller.RetrySave();
                }

                if (!controller.HasUnsavedRecord)
                {
                    // Clear any closed or pending-repeat session on module exit.
                    controller.AbortTraining("离开 M02 服务器系统安装模块");
                }
            }

            trainingActive = false;
            awaitingStudentId = false;
            passiveForSharedSession = false;
            completionHandled = false;
            decisionDispatched = false;
            teacherReviewPending = false;
            continueForwarded = false;
            resetFailed = false;
            recordsPanelOpen = false;
            recordsExportMessage = string.Empty;
            if (bootstrap != null)
            {
                bootstrap.SetTrainingGateLocked(false);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(false);
            }

            if (panel != null) panel.HideAll();
            uiDirty = true;
        }

        private void EnsureInteractiveModeAndGate()
        {
            if (!m02NodeActive) return;
            if (IsSharedSessionActive())
            {
                if (!passiveForSharedSession)
                {
                    passiveForSharedSession = true;
                    awaitingStudentId = false;
                    trainingActive = false;
                    uiDirty = true;
                }

                if (bootstrap != null)
                {
                    bootstrap.SetTrainingGateLocked(false);
                    if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(false);
                }

                return;
            }

            if (passiveForSharedSession)
            {
                passiveForSharedSession = false;
                if (!trainingActive && !awaitingStudentId)
                {
                    awaitingStudentId = true;
                }

                uiDirty = true;
            }

            if (bootstrap == null) return;
            if (awaitingStudentId && !trainingActive)
            {
                bootstrap.SetTrainingGateLocked(true);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(true);
            }
            else if (trainingActive)
            {
                if (!resetFailed) bootstrap.SetTrainingGateLocked(false);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(true);
            }
        }

        private NodePanelBase FindActiveM02Node(bool requireTopic)
        {
            if (cachedM02Node != null && IsM02Node(cachedM02Node, requireTopic)) return cachedM02Node;
            cachedM02Node = null;
            NodePanelBase[] nodes = Resources.FindObjectsOfTypeAll<NodePanelBase>();
            Scene ownScene = gameObject.scene;
            for (int index = 0; index < nodes.Length; index++)
            {
                NodePanelBase node = nodes[index];
                if (node == null || node.gameObject.scene != ownScene) continue;
                if (!IsM02Node(node, requireTopic)) continue;
                cachedM02Node = node;
                return node;
            }

            return null;
        }

        private static bool IsM02Node(NodePanelBase node, bool requireTopic)
        {
            if (node == null || !node.isActiveAndEnabled || node.datas == null ||
                node.datas.name != M02TrainingContract.NodeName) return false;
            if (!requireTopic) return true;
            return node.activeChild != null && node.activeChild.datas != null;
        }

        private T FindSceneComponent<T>() where T : Component
        {
            Scene ownScene = gameObject.scene;
            T[] found = Resources.FindObjectsOfTypeAll<T>();
            for (int index = 0; index < found.Length; index++)
            {
                T component = found[index];
                if (component != null && component.gameObject.scene == ownScene) return component;
            }

            return null;
        }

        private static bool IsSharedSessionActive()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            return boot != null && boot.RoomService != null && boot.RoomService.IsInRoom;
        }

        // ------------------------------------------------------------ 错误与完成事件

        private void HandleValidationRejected(string code)
        {
            if (controller == null || !controller.HasActiveAttempt) return;
            if (string.IsNullOrWhiteSpace(code)) return;
            controller.ReportError(code);
        }

        private void HandleCompletionStepCompleted()
        {
            if (controller == null || !controller.HasActiveAttempt) return;
            if (completionHandled) return;
            completionHandled = true;
            EnsureReferences();
            bool requiredComplete = bootstrap != null && bootstrap.AllRequiredStepsCompletedByUser;
            controller.CompleteAttempt(requiredComplete);
            if (controller.LastRecord == null)
            {
                ActionError = controller.LastError ?? "无法提交本次训练结果。";
                teacherReviewPending = true;
            }
            else
            {
                ActionError = string.Empty;
                decisionDispatched = false;
                teacherReviewPending = false;
                resetFailed = false;
            }

            uiDirty = true;
            RefreshUiIfPlaying();
        }

        private void HandleResultReady()
        {
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        private void HandleRepeatRequested()
        {
            decisionDispatched = true;
            EnsureReferences();
            if (controller == null || controller.LastRecord == null ||
                controller.LastRecord.decision.action != TrainingAction.Repeat)
            {
                ActionError = "当前结果不是继续练习安排。";
                teacherReviewPending = true;
                uiDirty = true;
                RefreshUiIfPlaying();
                return;
            }

            if (bootstrap == null)
            {
                FailReset("缺少 M02 引导组件，无法执行整项重置。");
                return;
            }

            // 必须先在原 M02 上完成整项重置并通过校验，再开始下一次尝试。
            if (!bootstrap.TryResetForTrainingAttempt(out string resetError))
            {
                FailReset("重置失败，已停止自动重练，请教师处理：" + resetError);
                return;
            }

            controller.BeginNextAttempt();
            if (!controller.HasActiveAttempt)
            {
                FailReset("M02 已重置，但无法开始下一次练习：" +
                          (controller.LastError ?? "未知错误") + "，已停止自动重练，请教师处理。");
                return;
            }

            completionHandled = false;
            decisionDispatched = false;
            teacherReviewPending = false;
            continueForwarded = false;
            resetFailed = false;
            awaitingStudentId = false;
            trainingActive = true;
            ActionError = string.Empty;
            StatusMessage = "已完整重置 M02，开始第 " + controller.CurrentAttempt + " 次练习。";
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        private void FailReset(string message)
        {
            resetFailed = true;
            teacherReviewPending = true;
            decisionDispatched = true;
            ActionError = message;
            if (bootstrap != null)
            {
                bootstrap.SetTrainingGateLocked(true);
                if (bootstrap.CompletionStep != null) bootstrap.CompletionStep.SetHoldForTraining(true);
            }

            uiDirty = true;
            RefreshUiIfPlaying();
        }

        private void HandleContinueRequested()
        {
            decisionDispatched = true;
            EnsureReferences();
            if (controller == null || controller.LastRecord == null ||
                controller.LastRecord.decision.action != TrainingAction.Continue)
            {
                ActionError = "当前结果不允许进入后续教学。";
                teacherReviewPending = true;
                uiDirty = true;
                RefreshUiIfPlaying();
                return;
            }

            if (bootstrap == null)
            {
                ActionError = "缺少 M02 引导组件，无法进入后续教学。";
                teacherReviewPending = true;
                uiDirty = true;
                RefreshUiIfPlaying();
                return;
            }

            if (!controller.LastRecord.requiredStepsCompleted || !bootstrap.AllRequiredStepsCompletedByUser)
            {
                ActionError = "必要步骤未全部完成，禁止进入后续教学。";
                teacherReviewPending = true;
                uiDirty = true;
                RefreshUiIfPlaying();
                return;
            }

            if (!bootstrap.TryContinueAfterTrainingCompletion(out string error))
            {
                ActionError = "无法继续 M02 原流程：" + error;
                teacherReviewPending = true;
                uiDirty = true;
                RefreshUiIfPlaying();
                return;
            }

            continueForwarded = true;
            ActionError = string.Empty;
            StatusMessage = "M02 训练已完成，按原流程进入后续教学。";
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        private void HandleTeacherReviewRequested()
        {
            decisionDispatched = true;
            teacherReviewPending = true;
            ActionError = string.Empty;
            uiDirty = true;
            RefreshUiIfPlaying();
        }

        // ------------------------------------------------------------ 界面

        private void RefreshUiIfPlaying()
        {
            if (!Application.isPlaying) return;
            RefreshUi();
        }

        private void RefreshUi()
        {
            if (!Application.isPlaying) return;
            if (!m02NodeActive || passiveForSharedSession)
            {
                if (panel != null) panel.HideAll();
                return;
            }

            EnsurePanel();
            if (panel == null) return;
            if (awaitingStudentId && !trainingActive)
            {
                panel.ShowStart(studentIdDraft, StartValidationError, CurrentPolicyNotice());
                return;
            }

            bool hasResult = trainingActive && controller != null && controller.LastRecord != null &&
                             !controller.HasActiveAttempt && !continueForwarded;
            if (hasResult)
            {
                if (recordsPanelOpen)
                {
                    if (cachedRecords == null) RefreshRecordsCache();
                    panel.ShowRecords(cachedRecords, cachedInvalidRecordCount,
                        controller.RecordsDirectory, recordsExportMessage);
                }
                else
                {
                    panel.ShowResult(BuildResultView());
                }

                return;
            }

            panel.HideAll();
        }

        private void EnsurePanel()
        {
            if (panel != null) return;
            panel = M02TrainingPanel.Create(transform);
            panel.onStartRequested = HandleStartRequested;
            panel.onRetrySave = HandleRetrySaveRequested;
            panel.onApplyDecision = HandleApplyDecisionRequested;
            panel.onOpenRecords = HandleOpenRecordsRequested;
            panel.onCloseRecords = HandleCloseRecordsRequested;
            panel.onRefreshRecords = HandleRefreshRecordsRequested;
            panel.onExportCsv = HandleExportCsvRequested;
        }

        private void HandleStartRequested(string rawStudentId)
        {
            TrySubmitStudentId(rawStudentId);
        }

        private void HandleRetrySaveRequested()
        {
            TryRetrySave();
        }

        private void HandleApplyDecisionRequested()
        {
            TryApplyDecision();
        }

        private void HandleOpenRecordsRequested()
        {
            OpenRecordsPanel();
        }

        private void HandleCloseRecordsRequested()
        {
            CloseRecordsPanel();
        }

        private void HandleRefreshRecordsRequested()
        {
            RefreshRecordsFromUi();
        }

        private void HandleExportCsvRequested()
        {
            ExportRecordsCsv();
        }

        private void RefreshRecordsCache()
        {
            if (controller == null)
            {
                cachedRecords = new List<AttemptRecord>();
                cachedInvalidRecordCount = 0;
                return;
            }

            cachedRecords = controller.LoadRecords();
            cachedInvalidRecordCount = controller.InvalidRecordCount;
        }

        private string CurrentPolicyNotice()
        {
            TrainingPolicy rules = controller != null && controller.policy != null
                ? controller.policy.rules
                : null;
            return TrainingLabels.PolicyNotice(rules);
        }

        private M02TrainingResultView BuildResultView()
        {
            AttemptRecord record = controller.LastRecord;
            TrainingDecision decision = record.decision;
            bool unsaved = controller.HasUnsavedRecord;
            bool teacherApplied = decisionDispatched && decision.action == TrainingAction.TeacherReview &&
                                  teacherReviewPending;
            string teacherStatus = string.Empty;
            if (resetFailed)
            {
                teacherStatus = "重置/继续失败，系统已停止自动重练与继续，等待教师处理。";
            }
            else if (teacherApplied || (teacherReviewPending && !string.IsNullOrEmpty(ActionError)))
            {
                teacherStatus = "训练已暂停，等待教师处理；系统不会自动追加练习或推进模块。";
            }
            else if (decision.action == TrainingAction.TeacherReview && !decisionDispatched)
            {
                teacherStatus = "执行安排后将暂停训练并等待教师处理，不会自动追加练习。";
            }

            string applyLabel;
            if (teacherApplied)
            {
                applyLabel = "已等待教师处理";
            }
            else
            {
                applyLabel = "执行安排：" + TrainingLabels.Action(decision.action);
            }

            bool canApply = !unsaved && !decisionDispatched && !resetFailed;
            if (unsaved)
            {
                ActionError = string.IsNullOrEmpty(ActionError)
                    ? "记录保存失败，训练安排已阻止。请解决文件写入问题后重试保存。"
                    : ActionError;
            }

            return new M02TrainingResultView
            {
                stateText = TrainingLabels.State(decision.state),
                actionText = TrainingLabels.Action(decision.action),
                reasonText = decision.reason,
                attemptText = "第 " + record.attemptNumber + " 次尝试 ｜ 计划总次数 " +
                              decision.plannedTotalAttempts + " ｜ 明确错误 " +
                              (record.errorCodes != null ? record.errorCodes.Count : 0) +
                              " ｜ 交互问题 " +
                              (record.interactionIssues != null ? record.interactionIssues.Count : 0),
                unsavedWarning = unsaved
                    ? "记录保存失败，训练安排已阻止。请解决文件存储问题后重试保存。"
                    : string.Empty,
                actionError = ActionError ?? string.Empty,
                teacherStatus = teacherStatus,
                policyNotice = CurrentPolicyNotice(),
                canRetrySave = unsaved,
                canApplyDecision = canApply,
                applyButtonLabel = applyLabel
            };
        }
    }
}
