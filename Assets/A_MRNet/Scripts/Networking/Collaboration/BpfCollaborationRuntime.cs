using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// 协议 v5 协作运行时（由 BpfNetworkBootstrap 自动挂载）：
    ///   - Host：采样共享面板与各模块状态、维护权威版本、即时可靠广播；
    ///   - Client：接收 TopicState / CollaborationState、分片快照原子应用、
    ///     晚加入/重连拉取、业务结果处理；
    ///   - 单向约束：Client 只向 Host 发请求，Host 才广播权威状态。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BpfCollaborationRuntime : MonoBehaviour
    {
        private const string LogTag = "Bpf|Sync";
        private const float SnapshotApplyRetryDelay = 0.1f;
        private const float HeartbeatDesyncGrace = 0.25f;
        private const float ContinuousMoveEpsilonSq = 0.000004f;
        private const float ContinuousRotEpsilon = 0.002f;

        private sealed class LiveChunkMeta
        {
            public string nodeName;
            public string moduleKey;
            public int stateVersion;
        }

        private sealed class PendingModuleRetry
        {
            public string nodeName;
            public string moduleKey;
            public string stateJson;
            public int stateVersion;
            public float lastAttemptTime;
        }

        private struct PoseSample
        {
            public Vector3 position;
            public Quaternion rotation;

            public bool Near(in PoseSample other)
            {
                return (position - other.position).sqrMagnitude <= ContinuousMoveEpsilonSq &&
                    Quaternion.Angle(rotation, other.rotation) <= 0.2f;
            }
        }

        private static int processEpochCounter;

        public static BpfCollaborationRuntime Instance { get; private set; }

        private readonly BpfCollaborationAuthority authority = new BpfCollaborationAuthority();
        private readonly BpfObjectClaimTable localClaims = new BpfObjectClaimTable();
        private readonly BpfSnapshotAssembler snapshotAssembler = new BpfSnapshotAssembler();
        private readonly BpfSnapshotAssembler liveAssembler = new BpfSnapshotAssembler();
        private readonly Dictionary<string, LiveChunkMeta> liveChunkMeta =
            new Dictionary<string, LiveChunkMeta>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> appliedModuleVersions =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> lastModuleStates =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingModuleRetry> pendingModuleRetries =
            new Dictionary<string, PendingModuleRetry>(StringComparer.Ordinal);
        private float nextPendingModuleRetryTime;
        private int snapshotApplyFailureCount;

        private bool sessionActive;
        private float nextHeartbeatTime;
        private float nextWaitingCalibrationLogTime;
        private bool hostStateEventsRegistered;
        private bool hostStateDirty;
        private float nextHostFallbackSyncTime;
        private float nextContinuousTickTime;
        private float nextAckTime;
        private float lastAuthoritativeReceiveTime;

        // ---- Host ----
        private int stateEpoch;
        private int sessionEpoch;
        private uint snapshotSeq;
        private bool hostPlayingInitialized;
        private bool hostInitialSnapshotSent;
        private readonly BpfHostSyncTracker hostSyncTracker = new BpfHostSyncTracker();
        private readonly List<BpfHostSyncDirective> syncDirectives = new List<BpfHostSyncDirective>();
        private readonly BpfContinuousChannelTable continuousTable = new BpfContinuousChannelTable();
        private readonly Dictionary<string, PoseSample> hostLastSamples =
            new Dictionary<string, PoseSample>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> hostMovingObjects =
            new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly Dictionary<string, BpfObjectId> idByKey =
            new Dictionary<string, BpfObjectId>(StringComparer.Ordinal);
        private uint lastClaimSeq;
        private string previewOwnerChannel = string.Empty;
        private ulong previewOwnerClientId;

        // ---- Client ----
        private bool playingInitialized;
        private bool hasRemoteTopicState;
        private BpfTopicStatePayload remoteTopicState;
        private bool remoteTopicPendingApply;
        private int remoteTopicContentVersion;
        private BpfTopicSnapshot remoteTopicSnapshot = BpfTopicSnapshot.Empty;
        private bool hasPendingCommit;
        private BpfStateCommitPayload pendingCommit;
        private float pendingCommitSince;
        private int appliedStateVersion;
        private ulong appliedStateHash;
        private bool clientSnapshotReady;
        private bool clientSyncHealthy;
        private float nextSnapshotRequestTime;
        private float nextSnapshotApplyTime;
        private float snapshotStageSince;
        private int snapshotRequestCount;
        private byte lastSnapshotRequestReason;
        private uint clientRequestSeq;
        private uint lastClientRequestSeq;
        private float remoteSwitchWarnTime;
        private float lastHeartbeatTime;
        private int lastHeartbeatVersion;
        private ulong lastHeartbeatHash;
        private float heartbeatAheadSince = -1f;
        private float lastAckSentVersion = -1f;
        private ulong lastAckSentHash;
        private uint nextPreviewSeq;

        // ---- Client 快照暂存 ----
        private readonly BpfClientSnapshotBuffer snapshotBuffer = new BpfClientSnapshotBuffer();
        private BpfTopicStatePayload stagedSnapshotTopic;
        private bool hasStagedSnapshotTopic;
        private Dictionary<string, string> stagedSnapshotModules;
        private readonly Dictionary<ulong, BpfRackAssemblyEntityPayload> stagedSnapshotRacks =
            new Dictionary<ulong, BpfRackAssemblyEntityPayload>();
        private readonly Dictionary<BpfObjectId, BpfObjectState> stagedSnapshotObjects =
            new Dictionary<BpfObjectId, BpfObjectState>();
        private readonly Dictionary<BpfObjectId, BpfInteractiveSnapshotItem> stagedSnapshotInteractive =
            new Dictionary<BpfObjectId, BpfInteractiveSnapshotItem>();
        private bool hasSnapshotCommit;
        private BpfStateCommitPayload stagedSnapshotCommit;
        private readonly List<Action> deferredClientActions = new List<Action>();

        // ---- 绘制预览 ----
        private BpfContinuousPreviewPayload lastRemotePreview;
        private bool hasRemotePreview;

        // ---- BusinessResult ----
        private BpfBusinessResultPayload lastBusinessResult;
        private bool hasBusinessResult;

        public BpfCollaborationAuthority Authority => authority;
        public int StateVersion => authority.StateVersion;
        public int AppliedStateVersion => appliedStateVersion;
        public ulong AppliedStateHash => appliedStateHash;
        public int SessionEpoch => sessionEpoch;
        public float ContinuousStateHz => ResolveSettings().EffectiveContinuousHz;
        public bool ClientSnapshotReady => clientSnapshotReady;
        public bool ClientSyncHealthy => clientSyncHealthy;
        public bool IsClientSnapshotStaging => snapshotBuffer.IsStaging || hasSnapshotCommit;
        public uint ClientRequestSeq => clientRequestSeq;
        public BpfBusinessResultPayload LastBusinessResult => lastBusinessResult;
        public bool HasBusinessResult => hasBusinessResult;
        public BpfRequestOutcome LastClientOutcome { get; private set; }

        public event Action<BpfBusinessResultPayload> BusinessResultReceived;

        private void Awake()
        {
            Instance = this;
        }

        private void OnEnable()
        {
            RegisterHostStateEvents();
            SceneManager.sceneLoaded -= HandleRuntimeSceneLoaded;
            SceneManager.sceneLoaded += HandleRuntimeSceneLoaded;
        }

        private void OnDisable()
        {
            UnregisterHostStateEvents();
            SceneManager.sceneLoaded -= HandleRuntimeSceneLoaded;
        }

        private void OnDestroy()
        {
            UnregisterHostStateEvents();
            SceneManager.sceneLoaded -= HandleRuntimeSceneLoaded;
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void HandleRuntimeSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            hostStateDirty = true;
            nextHostFallbackSyncTime = 0f;
            UnregisterHostStateEvents();
            RegisterHostStateEvents();
        }

        private void RegisterHostStateEvents()
        {
            if (hostStateEventsRegistered)
            {
                return;
            }

            try
            {
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.更新节点, OnHostStateStringEvent);
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.更新题目, OnHostStateStringEvent);
                TexCore_EventCenter.AddListener<string>(TexCore_EventType.完成题目, OnHostStateStringEvent);
                TexCore_EventCenter.AddListener<int, int, int>(
                    TexCore_EventType.设置物体状态, OnHostObjectStateEvent);
                hostStateEventsRegistered = true;
            }
            catch (Exception)
            {
                // 场景加载期间共享事件表可能暂不可用，下一帧/场景加载后重试注册。
                hostStateEventsRegistered = false;
            }
        }

        private void UnregisterHostStateEvents()
        {
            if (!hostStateEventsRegistered)
            {
                return;
            }

            try
            {
                TexCore_EventCenter.RemoveListener<string>(TexCore_EventType.更新节点, OnHostStateStringEvent);
                TexCore_EventCenter.RemoveListener<string>(TexCore_EventType.更新题目, OnHostStateStringEvent);
                TexCore_EventCenter.RemoveListener<string>(TexCore_EventType.完成题目, OnHostStateStringEvent);
                TexCore_EventCenter.RemoveListener<int, int, int>(
                    TexCore_EventType.设置物体状态, OnHostObjectStateEvent);
            }
            catch (Exception)
            {
                // 另一个场景组件可能已清空共享事件表。
            }

            hostStateEventsRegistered = false;
        }

        private void OnHostStateStringEvent(string _)
        {
            hostStateDirty = true;
        }

        private void OnHostObjectStateEvent(int _, int __, int ___)
        {
            hostStateDirty = true;
        }

        private void Update()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.RoomService == null || !boot.RoomService.IsInRoom ||
                boot.NetworkManager == null || !boot.NetworkManager.IsListening)
            {
                if (sessionActive)
                {
                    ResetSessionState();
                }

                return;
            }

            sessionActive = true;
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                if (Time.unscaledTime >= nextWaitingCalibrationLogTime)
                {
                    nextWaitingCalibrationLogTime = Time.unscaledTime + 2f;
                    BpfNetLog.Warning(LogTag, "sync_waiting_for_calibration",
                        "协作同步尚未开启：当前会话阶段=" + boot.SessionPhase + "，请先完成校准");
                }

                return;
            }

            if (boot.NetworkManager.IsHost)
            {
                if (!hostPlayingInitialized)
                {
                    BeginHostPlayingSession();
                }

                EnsureHostContextCaptured();
                float now = Time.unscaledTime;
                if (hostStateDirty)
                {
                    hostStateDirty = false;
                    SyncHostStateIfNeeded();
                    nextHostFallbackSyncTime = now + 0.1f;
                }
                else if (now >= nextHostFallbackSyncTime)
                {
                    nextHostFallbackSyncTime = now + 0.1f;
                    SyncHostStateIfNeeded();
                }

                TickHostContinuity(boot);
                BpfSceneMirror.HostTick();
            }
            else
            {
                if (!playingInitialized)
                {
                    playingInitialized = true;
                    clientSnapshotReady = false;
                    clientSyncHealthy = false;
                    nextSnapshotRequestTime = 0f;
                    snapshotRequestCount = 0;
                }

                TickClientSnapshotRequest(boot);
                ApplyPendingRemoteTopic();
                TryProcessPendingCommit();
                TryApplyStagedSnapshot();
                TickPendingModuleRetries();
                TickClientHealth(boot);
                BpfSceneMirror.ClientTick();
            }
        }

        // ------------------------------------------------------------ 会话重置

        public void ResetSessionState()
        {
            authority.ResetSession();
            localClaims.Clear();
            appliedModuleVersions.Clear();
            lastModuleStates.Clear();
            pendingModuleRetries.Clear();
            nextPendingModuleRetryTime = 0f;
            snapshotApplyFailureCount = 0;
            snapshotAssembler.Reset();
            liveAssembler.Reset();
            liveChunkMeta.Clear();
            hasRemoteTopicState = false;
            remoteTopicState = default;
            remoteTopicPendingApply = false;
            remoteTopicContentVersion = 0;
            remoteTopicSnapshot = BpfTopicSnapshot.Empty;
            hasPendingCommit = false;
            pendingCommit = default;
            appliedStateVersion = 0;
            appliedStateHash = 0;
            clientSnapshotReady = false;
            clientSyncHealthy = false;
            hostPlayingInitialized = false;
            hostInitialSnapshotSent = false;
            playingInitialized = false;
            snapshotRequestCount = 0;
            nextSnapshotRequestTime = 0f;
            nextSnapshotApplyTime = 0f;
            snapshotStageSince = 0f;
            lastSnapshotRequestReason = BpfSnapshotRequestReason.Initial;
            clientRequestSeq = 0;
            lastClientRequestSeq = 0;
            stateEpoch = 0;
            sessionEpoch = 0;
            snapshotSeq = 0;
            pendingCommitSince = 0f;
            lastClaimSeq = 0;
            nextHeartbeatTime = 0f;
            nextWaitingCalibrationLogTime = 0f;
            hostStateDirty = false;
            nextHostFallbackSyncTime = 0f;
            nextContinuousTickTime = 0f;
            nextAckTime = 0f;
            lastAuthoritativeReceiveTime = 0f;
            lastHeartbeatTime = 0f;
            lastHeartbeatVersion = 0;
            lastHeartbeatHash = 0;
            heartbeatAheadSince = -1f;
            lastAckSentVersion = -1f;
            lastAckSentHash = 0;
            nextPreviewSeq = 0;
            hostSyncTracker.Reset();
            continuousTable.Reset();
            hostLastSamples.Clear();
            hostMovingObjects.Clear();
            idByKey.Clear();
            syncDirectives.Clear();
            ClearSnapshotStage();
            deferredClientActions.Clear();
            hasRemotePreview = false;
            lastRemotePreview = default;
            previewOwnerChannel = string.Empty;
            previewOwnerClientId = 0;
            hasBusinessResult = false;
            sessionActive = false;
            BpfObjectStateRegistry.Clear();
            BpfInteractiveRegistry.ResetSessionState();
            BpfStepAuthority.SetRemoteApplying(false);
            BpfSceneMirror.ResetSessionState();
            BpfCollaborationModuleRegistry.ResetAll();
        }

        // ------------------------------------------------------------ 服务端上下文与同步

        /// <summary>Host 侧确保权威状态至少捕获当前活动面板的节点/题目上下文（不递增版本）。</summary>
        public void EnsureHostContextCaptured()
        {
            if (authority.ActiveNodeName.Length > 0 && authority.ActiveTopicName.Length > 0)
            {
                return;
            }

            BpfTopicSnapshot snapshot = CaptureTopicSnapshot();
            if (snapshot.HasContext)
            {
                authority.SyncTopicSnapshot(snapshot, false);
            }
        }

        /// <summary>Host 每帧采样面板与模块状态；有变化时递增版本并即时可靠广播。</summary>
        public bool SyncHostStateIfNeeded()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.NetworkManager == null || !boot.NetworkManager.IsHost)
            {
                return false;
            }

            BpfTopicSnapshot snapshot = CaptureTopicSnapshot();
            if (!snapshot.HasContext)
            {
                return false;
            }

            bool topicChanged = !authority.TopicSnapshot.SameContent(snapshot);
            List<IBpfCollaborativeModule> modules = BpfCollaborationModuleRegistry.Snapshot();
            List<string> changedModuleKeys = new List<string>();
            List<BpfModuleStateRecord> changedModules = new List<BpfModuleStateRecord>();
            for (int i = 0; i < modules.Count; i++)
            {
                IBpfCollaborativeModule module = modules[i];
                if (module == null || string.IsNullOrEmpty(module.ModuleKey))
                {
                    continue;
                }

                string state;
                try
                {
                    state = module.CaptureState() ?? string.Empty;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[Bpf|Collab] capture failed for " + module.ModuleKey + ": " + e.Message);
                    continue;
                }

                BpfModuleStateRecord existing;
                bool hasExisting = authority.TryGetModuleState(module.NodeName, module.ModuleKey, out existing);
                if (!hasExisting && string.IsNullOrEmpty(state))
                {
                    continue; // 未激活/无状态模块不占用快照与版本。
                }

                string normalized = BpfCollabJson.NormalizeState(state);
                if (hasExisting &&
                    string.Equals(existing.stateJson ?? string.Empty, normalized, StringComparison.Ordinal))
                {
                    continue;
                }

                changedModuleKeys.Add(module.ModuleKey);
                changedModules.Add(new BpfModuleStateRecord
                {
                    nodeName = module.NodeName ?? string.Empty,
                    moduleKey = module.ModuleKey,
                    stateJson = normalized,
                });
            }

            if (!topicChanged && changedModules.Count == 0)
            {
                return false;
            }

            hostStateDirty = false;
            authority.BumpStateVersion();
            if (topicChanged)
            {
                authority.SyncTopicSnapshot(snapshot, false);
            }

            for (int i = 0; i < changedModules.Count; i++)
            {
                BpfModuleStateRecord record = changedModules[i];
                authority.SyncModuleState(record.nodeName, record.moduleKey, record.stateJson, false);
            }

            // 立即可靠广播：题目状态总是携带新版本，模块状态按受影响模块推送。
            BroadcastTopicState(false);
            for (int i = 0; i < changedModules.Count; i++)
            {
                BpfModuleStateRecord record = changedModules[i];
                BroadcastModuleState(record.nodeName, record.moduleKey, record.stateJson);
            }

            BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
            BpfNetLog.Info(LogTag, "state_synced",
                "Host 权威版本 v" + authority.StateVersion
                + " topic=" + (topicChanged ? "changed" : "same")
                + " modules=" + changedModules.Count);
            return true;
        }

        private void BeginHostPlayingSession()
        {
            hostPlayingInitialized = true;
            hostInitialSnapshotSent = false;
            sessionEpoch = ++processEpochCounter;
            authority.ResetSession();
            stateEpoch = 0;
            snapshotSeq = 0;
            lastClaimSeq = 0;
            hostSyncTracker.Reset();
            continuousTable.Reset();
            hostLastSamples.Clear();
            hostMovingObjects.Clear();
            idByKey.Clear();
            nextHeartbeatTime = 0f;
            nextContinuousTickTime = Time.unscaledTime;
            hostStateDirty = false;
            nextHostFallbackSyncTime = 0f;
            EnsureConnectedClients(Time.unscaledTime);
            EnsureHostContextCaptured();
            SyncHostStateIfNeeded();
            TryBroadcastInitialSnapshot();
            BpfNetLog.Info(LogTag, "host_playing_started",
                "epoch=" + sessionEpoch + " version=" + authority.StateVersion);
        }

        private void TryBroadcastInitialSnapshot()
        {
            if (hostInitialSnapshotSent || !authority.TopicSnapshot.HasContext)
            {
                return;
            }

            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            ulong localId = manager.LocalClientId;
            for (int i = 0; i < manager.ConnectedClientsIds.Count; i++)
            {
                ulong clientId = manager.ConnectedClientsIds[i];
                if (clientId == localId)
                {
                    continue;
                }

                SendFullSnapshotTo(clientId);
            }

            hostInitialSnapshotSent = true;
        }

        private void EnsureConnectedClients(float now)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            ulong localId = manager.LocalClientId;
            for (int i = 0; i < manager.ConnectedClientsIds.Count; i++)
            {
                ulong clientId = manager.ConnectedClientsIds[i];
                if (clientId == localId)
                {
                    continue;
                }

                if (!hostSyncTracker.Contains(clientId))
                {
                    hostSyncTracker.OnConnected(clientId, now);
                }
            }
        }

        private void TickHostContinuity(BpfNetworkBootstrap boot)
        {
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            float now = Time.unscaledTime;
            EnsureConnectedClients(now);
            TryBroadcastInitialSnapshot();

            int remoteClients = 0;
            ulong localId = manager.LocalClientId;
            for (int i = 0; i < manager.ConnectedClientsIds.Count; i++)
            {
                if (manager.ConnectedClientsIds[i] != localId)
                {
                    remoteClients++;
                }
            }

            if (remoteClients == 0)
            {
                return;
            }

            BpfLanNetworkSettings settings = boot.Settings;
            float heartbeatInterval = 1f / settings.EffectiveHeartbeatHz;
            if (now >= nextHeartbeatTime)
            {
                nextHeartbeatTime = now + heartbeatInterval;
                SendHeartbeatToAll();
            }

            syncDirectives.Clear();
            hostSyncTracker.Tick(now, settings.EffectiveSnapshotRetrySeconds,
                settings.EffectiveReliableStateRetryCount,
                settings.EffectiveDesyncTimeoutSeconds * 2f, syncDirectives);
            if (syncDirectives.Count > 0)
            {
                List<BpfHostSyncDirective> directives =
                    new List<BpfHostSyncDirective>(syncDirectives);
                for (int i = 0; i < directives.Count; i++)
                {
                    BpfHostSyncDirective directive = directives[i];
                    if (directive.kind == BpfHostSyncDirectiveKind.RetryTargeted)
                    {
                        SendTargetedResend(directive.clientId);
                    }
                    else
                    {
                        SendFullSnapshotTo(directive.clientId);
                    }
                }
            }

            float continuousInterval = 1f / settings.EffectiveContinuousHz;
            if (now >= nextContinuousTickTime)
            {
                if (now - nextContinuousTickTime > continuousInterval * 2f)
                {
                    nextContinuousTickTime = now + continuousInterval;
                }
                else
                {
                    nextContinuousTickTime += continuousInterval;
                }

                TickHostContinuousTransforms(now, settings.EffectiveDesyncTimeoutSeconds);
            }
        }

        private void SendHeartbeatToAll()
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            if (!authority.TopicSnapshot.HasContext && authority.StateVersion == 0)
            {
                return;
            }

            BpfSyncHeartbeatPayload payload = new BpfSyncHeartbeatPayload
            {
                epoch = sessionEpoch,
                stateVersion = authority.StateVersion,
                stateHash = ComputeHostStateHash(),
            };
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(64, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.SyncHeartbeat, writer,
                        NetworkDelivery.Unreliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "heartbeat_send_failed", e.Message);
            }
        }

        private void SendTargetedResend(ulong clientId)
        {
            if (!authority.TopicSnapshot.HasContext)
            {
                return;
            }

            BpfNetLog.Info(LogTag, "state_resend", "client=" + clientId
                + " version=" + authority.StateVersion);
            SendTopicStatePayloadToClient(clientId, false, string.Empty);
            List<BpfModuleStateRecord> records = authority.SnapshotModuleStates();
            for (int i = 0; i < records.Count; i++)
            {
                BpfModuleStateRecord record = records[i];
                if (string.IsNullOrEmpty(record.moduleKey))
                {
                    continue;
                }

                SendModuleStateToClient(clientId, record.nodeName, record.moduleKey,
                    record.stateJson ?? string.Empty);
            }

            SendCommitToClient(clientId, false, string.Empty, authority.StateVersion,
                ComputeHostStateHash());
        }

        private ulong ComputeHostStateHash()
        {
            List<BpfModuleStateRecord> records = authority.SnapshotModuleStates();

            // 哈希必须按「线上传输后的快照内容」计算：BuildTopicStatePayload 会把
            // 名称/选项/表单/专用状态截断到 FixedString 容量，客户端只能按截断后的
            // 值重建快照。若 Host 用未截断的原值算哈希，字段超长时两端哈希永远不等，
            // 每次快照都会被判 HashMismatch 并无限重拉。
            BpfTopicSnapshot topic = authority.TopicSnapshot;
            topic.nodeName = BpfCollabText.To64(topic.nodeName).ToString();
            topic.topicName = BpfCollabText.To64(topic.topicName).ToString();
            topic.selection = BpfCollabText.To512(topic.selection).ToString();
            topic.formValues = BpfCollabText.To512(topic.formValues).ToString();
            topic.specialState = BpfCollabText.To4096(topic.specialState).ToString();

            return BpfSyncHash.ComputeNormalized(authority.StateVersion, topic,
                records, BpfObjectStateRegistry.Snapshot());
        }

        public BpfTopicSnapshot CaptureTopicSnapshot()
        {
            PanelTopicBase panel = BpfStepAuthority.ResolveActiveTopicPanel();
            if (panel == null)
            {
                return BpfTopicSnapshot.Empty;
            }

            string nodeName = panel.controlPlane != null && panel.controlPlane.datas != null
                ? panel.controlPlane.datas.name ?? string.Empty
                : string.Empty;
            string topicName = panel.datas != null ? panel.datas.name ?? string.Empty : string.Empty;
            return new BpfTopicSnapshot
            {
                nodeName = nodeName,
                topicName = topicName,
                stepIndex = panel.stepIndex,
                haveScore = panel.haveScore,
                errorNum = panel.errorNum,
                isSubmit = panel.isSubmit,
                selection = panel.BuildSelectionState() ?? string.Empty,
                formValues = panel.BuildFormValues() ?? string.Empty,
                specialState = panel.BuildSpecialState() ?? string.Empty,
            };
        }

        /// <summary>Host 在权威请求执行后刷新快照（版本已由 Authority 递增）并广播。</summary>
        public void PublishHostStateAfterExecution()
        {
            BpfTopicSnapshot snapshot = CaptureTopicSnapshot();
            bool topicChanged = snapshot.HasContext && !authority.TopicSnapshot.SameContent(snapshot);
            if (snapshot.HasContext)
            {
                authority.SyncTopicSnapshot(snapshot, false);
            }

            List<IBpfCollaborativeModule> modules = BpfCollaborationModuleRegistry.Snapshot();
            List<BpfModuleStateRecord> changed = new List<BpfModuleStateRecord>();
            for (int i = 0; i < modules.Count; i++)
            {
                IBpfCollaborativeModule module = modules[i];
                if (module == null || string.IsNullOrEmpty(module.ModuleKey))
                {
                    continue;
                }

                string state;
                try
                {
                    state = module.CaptureState() ?? string.Empty;
                }
                catch (Exception)
                {
                    continue;
                }

                BpfModuleStateRecord existing;
                bool hasExisting = authority.TryGetModuleState(module.NodeName, module.ModuleKey, out existing);
                if (!hasExisting && string.IsNullOrEmpty(state))
                {
                    continue;
                }

                string normalized = BpfCollabJson.NormalizeState(state);
                if (hasExisting &&
                    string.Equals(existing.stateJson ?? string.Empty, normalized, StringComparison.Ordinal))
                {
                    continue;
                }

                authority.SyncModuleState(module.NodeName, module.ModuleKey, normalized, false);
                changed.Add(new BpfModuleStateRecord
                {
                    nodeName = module.NodeName,
                    moduleKey = module.ModuleKey,
                    stateJson = normalized,
                });
            }

            if (topicChanged)
            {
                BroadcastTopicState(false);
            }

            for (int i = 0; i < changed.Count; i++)
            {
                BroadcastModuleState(changed[i].nodeName, changed[i].moduleKey,
                    changed[i].stateJson);
            }

            BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
            hostStateDirty = false;
        }

        // ------------------------------------------------------------ Host 请求处理

        /// <summary>
        /// Host 处理任意 Client 请求：按真实发送者校验/去重/执行权威逻辑，
        /// 回发 BusinessResult，并广播最新权威状态。
        /// </summary>
        public BpfRequestOutcome EvaluateHostClientRequest(in BpfRequestEnvelope request,
            Func<BpfRequestEnvelope, BpfAuthorityExecutionResult> executor)
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            bool playing = boot != null && boot.SessionPhase == BpfSessionPhase.Playing;
            EnsureHostContextCaptured();

            BpfRequestOutcome outcome = authority.EvaluateAndExecute(request, playing, executor);
            if (outcome.Accepted && !outcome.IsDuplicate)
            {
                if (outcome.StateChanged)
                {
                    PublishHostStateAfterExecution();
                }
            }

            SendBusinessResult(request, outcome);
            return outcome;
        }

        public void SendBusinessResult(in BpfRequestEnvelope request, in BpfRequestOutcome outcome)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            BpfBusinessResultPayload payload = new BpfBusinessResultPayload
            {
                requestSeq = request.RequestSeq,
                operation = (byte)request.Operation,
                accepted = outcome.Accepted,
                stateVersion = outcome.StateVersion,
                reason = BpfCollabText.To128(outcome.Reason ?? string.Empty),
                authoritativeState = BpfCollabText.To4096(outcome.AuthoritativeState ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessage(BpfNetMessage.BusinessResult, request.SenderClientId,
                        writer, BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "business_result_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ 广播

        public void BroadcastTopicState(bool isSnapshot, ulong targetClientId = ulong.MaxValue)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            BpfTopicSnapshot snapshot = authority.TopicSnapshot;
            BpfTopicStatePayload payload = BuildTopicStatePayload(snapshot, isSnapshot);

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    if (targetClientId == ulong.MaxValue)
                    {
                        messaging.SendNamedMessageToAll(
                            BpfNetMessage.TopicState, writer, BpfNetSend.ReliableState);
                    }
                    else
                    {
                        messaging.SendNamedMessage(BpfNetMessage.TopicState, targetClientId,
                            writer, BpfNetSend.ReliableState);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "topic_broadcast_failed", e.Message);
            }
        }

        private BpfTopicStatePayload BuildTopicStatePayload(BpfTopicSnapshot snapshot, bool isSnapshot,
            string snapshotId = null)
        {
            return new BpfTopicStatePayload
            {
                epoch = ++stateEpoch,
                stepIndex = snapshot.stepIndex,
                haveScore = snapshot.haveScore,
                errorNum = snapshot.errorNum,
                isSubmit = snapshot.isSubmit,
                topicName = BpfCollabText.To64(snapshot.topicName),
                nodeName = BpfCollabText.To64(snapshot.nodeName),
                selection = BpfCollabText.To512(snapshot.selection),
                stateVersion = authority.StateVersion,
                isSnapshot = isSnapshot,
                formValues = BpfCollabText.To512(snapshot.formValues),
                specialState = BpfCollabText.To4096(snapshot.specialState),
                sessionEpoch = sessionEpoch,
                snapshotId = BpfCollabText.To64(snapshotId ?? string.Empty),
            };
        }

        private void SendTopicStatePayloadToClient(ulong clientId, bool isSnapshot, string snapshotId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            BpfTopicStatePayload payload = BuildTopicStatePayload(authority.TopicSnapshot,
                isSnapshot, snapshotId);
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessage(BpfNetMessage.TopicState, clientId, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "topic_send_failed", e.Message);
            }
        }

        public void BroadcastModuleState(string nodeName, string moduleKey, string stateJson)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            SendModuleStateInternal(ulong.MaxValue, nodeName, moduleKey, stateJson);
        }

        private void SendModuleStateToClient(ulong clientId, string nodeName, string moduleKey,
            string stateJson)
        {
            SendModuleStateInternal(clientId, nodeName, moduleKey, stateJson);
        }

        private void SendModuleStateInternal(ulong targetClientId, string nodeName, string moduleKey,
            string stateJson)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            string state = BpfCollabJson.NormalizeState(stateJson);
            List<string> chunks = BpfSnapshotChunker.Split(state);
            string snapshotId = string.Empty;
            if (chunks.Count > 1)
            {
                snapshotId = "live-" + stateEpoch + "-" + (++snapshotSeq);
            }

            try
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    BpfCollaborationStatePayload payload = new BpfCollaborationStatePayload
                    {
                        stateVersion = authority.StateVersion,
                        snapshotId = BpfCollabText.To64(snapshotId),
                        snapshotIndex = i,
                        snapshotCount = chunks.Count,
                        nodeName = BpfCollabText.To64(nodeName ?? string.Empty),
                        moduleKey = BpfCollabText.To64(moduleKey ?? string.Empty),
                        stateJson = BpfCollabText.To4096(chunks[i]),
                        isSnapshotPart = false,
                        sessionEpoch = sessionEpoch,
                    };

                    using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                    {
                        writer.WriteNetworkSerializable(payload);
                        if (targetClientId == ulong.MaxValue)
                        {
                            messaging.SendNamedMessageToAll(
                                BpfNetMessage.CollaborationState, writer, BpfNetSend.ReliableState);
                        }
                        else
                        {
                            messaging.SendNamedMessage(BpfNetMessage.CollaborationState, targetClientId,
                                writer, BpfNetSend.ReliableState);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "module_broadcast_failed", e.Message);
            }
        }

        private void BroadcastStateCommit(bool isSnapshot, string snapshotId, ulong targetClientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            int version = authority.StateVersion;
            ulong hash = ComputeHostStateHash();
            float now = Time.unscaledTime;
            if (targetClientId == ulong.MaxValue)
            {
                ulong localId = manager.LocalClientId;
                for (int i = 0; i < manager.ConnectedClientsIds.Count; i++)
                {
                    ulong clientId = manager.ConnectedClientsIds[i];
                    if (clientId != localId)
                    {
                        SendCommitToClient(clientId, isSnapshot, snapshotId, version, hash);
                        if (!isSnapshot)
                        {
                            hostSyncTracker.TrackCommit(clientId, version, hash, now);
                        }
                    }
                }
            }
            else
            {
                SendCommitToClient(targetClientId, isSnapshot, snapshotId, version, hash);
                if (!isSnapshot)
                {
                    hostSyncTracker.TrackCommit(targetClientId, version, hash, now);
                }
            }
        }

        private void SendCommitToClient(ulong clientId, bool isSnapshot, string snapshotId,
            int version, ulong hash)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            BpfStateCommitPayload payload = new BpfStateCommitPayload
            {
                epoch = sessionEpoch,
                stateVersion = version,
                stateHash = hash,
                isSnapshot = isSnapshot,
                snapshotId = BpfCollabText.To64(snapshotId ?? string.Empty),
            };
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(128, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessage(BpfNetMessage.StateCommit, clientId, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "state_commit_send_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ 快照

        public void SendFullSnapshotTo(ulong clientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            // 先确保 Host 当前面板/模块状态已进入权威模型。
            SyncHostStateIfNeeded();
            if (!authority.TopicSnapshot.HasContext)
            {
                BpfNetLog.Info(LogTag, "snapshot_deferred", "client=" + clientId + " 无有效上下文");
                return;
            }

            string snapshotId = "snap-" + sessionEpoch + "-" + authority.StateVersion + "-" +
                (++snapshotSeq);
            int version = authority.StateVersion;
            ulong hash = ComputeHostStateHash();
            BpfSnapshotManifestPayload manifest = new BpfSnapshotManifestPayload
            {
                epoch = sessionEpoch,
                stateVersion = version,
                stateHash = hash,
                snapshotId = BpfCollabText.To64(snapshotId),
                sectionMask = BpfSnapshotSections.All,
            };
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(128, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(manifest);
                    manager.CustomMessagingManager.SendNamedMessage(BpfNetMessage.SnapshotManifest,
                        clientId, writer, BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_manifest_failed", e.Message);
                return;
            }

            // 固定顺序：Topic → Modules → Racks → Objects → Interactive → StateCommit。
            SendTopicStatePayloadToClient(clientId, true, snapshotId);
            List<BpfModuleStateRecord> records = authority.SnapshotModuleStates();
            SendCollabSnapshotMapToClient(clientId, snapshotId, version, records);
            SendRackSnapshotSectionsTo(clientId, snapshotId, version);
            SendObjectSnapshotSectionsTo(clientId, snapshotId, version, BpfObjectStateRegistry.Snapshot());
            SendInteractiveSnapshotSectionsTo(clientId, snapshotId, version);
            SendCommitToClient(clientId, true, snapshotId, version, hash);
            if (BpfSessionAVSync.Instance != null)
            {
                BpfSessionAVSync.Instance.SendCurrentVideoStateTo(clientId);
            }

            hostSyncTracker.TrackSnapshot(clientId, version, Time.unscaledTime);
            BpfNetLog.Info(LogTag, "snapshot_sent",
                "client=" + clientId + " v" + version + " id=" + snapshotId);
        }

        private void SendCollabSnapshotMapToClient(ulong clientId, string snapshotId, int version,
            List<BpfModuleStateRecord> records)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < records.Count; i++)
            {
                BpfModuleStateRecord record = records[i];
                if (string.IsNullOrEmpty(record.moduleKey))
                {
                    continue;
                }

                map[BpfCollaborationAuthority.ModuleStateKey(record.nodeName, record.moduleKey)] =
                    BpfCollabJson.NormalizeState(record.stateJson);
            }

            string serializedMap = BpfCollabJson.Serialize(map);
            List<string> chunks = BpfSnapshotChunker.Split(serializedMap);
            try
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    BpfCollaborationStatePayload payload = new BpfCollaborationStatePayload
                    {
                        stateVersion = version,
                        snapshotId = BpfCollabText.To64(snapshotId),
                        snapshotIndex = i,
                        snapshotCount = chunks.Count,
                        nodeName = BpfCollabText.To64(authority.ActiveNodeName),
                        moduleKey = BpfCollabText.To64("__snapshot__"),
                        stateJson = BpfCollabText.To4096(chunks[i]),
                        isSnapshotPart = true,
                        sessionEpoch = sessionEpoch,
                    };

                    using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                    {
                        writer.WriteNetworkSerializable(payload);
                        messaging.SendNamedMessage(BpfNetMessage.CollaborationState, clientId,
                            writer, BpfNetSend.ReliableState);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "collab_snapshot_failed", e.Message);
            }
        }

        private void SendRackSnapshotSectionsTo(ulong clientId, string snapshotId, int version)
        {
            List<BpfRackAssemblyEntityPayload> entities = BpfRackAssemblyNetwork.CollectSnapshotEntities();
            const int maxItems = 8;
            int partCount = Mathf.Max(1, Mathf.CeilToInt(entities.Count / (float)maxItems));
            for (int part = 0; part < partCount; part++)
            {
                int start = part * maxItems;
                int count = Mathf.Min(maxItems, Mathf.Max(0, entities.Count - start));
                List<BpfRackAssemblyEntityPayload> slice = new List<BpfRackAssemblyEntityPayload>(count);
                for (int i = 0; i < count; i++)
                {
                    slice.Add(entities[start + i]);
                }

                BpfRackAssemblyNetwork.SendSnapshotPart(clientId, sessionEpoch, snapshotId, version,
                    part, partCount, slice);
            }
        }

        private void SendObjectSnapshotSectionsTo(ulong clientId, string snapshotId, int version,
            List<BpfObjectState> states)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            const int maxItems = 32;
            int partCount = Mathf.Max(1, Mathf.CeilToInt(states.Count / (float)maxItems));
            for (int part = 0; part < partCount; part++)
            {
                int start = part * maxItems;
                int count = Mathf.Min(maxItems, Mathf.Max(0, states.Count - start));
                try
                {
                    using (FastBufferWriter writer = new FastBufferWriter(32768, Allocator.Temp))
                    {
                        writer.WriteValueSafe(count);
                        writer.WriteValueSafe(sessionEpoch);
                        writer.WriteValueSafe(BpfCollabText.To64(snapshotId));
                        writer.WriteValueSafe(version);
                        writer.WriteValueSafe(part);
                        writer.WriteValueSafe(partCount);
                        for (int i = 0; i < count; i++)
                        {
                            BpfObjectState state = states[start + i];
                            writer.WriteNetworkSerializable(state);
                        }

                        messaging.SendNamedMessage(BpfNetMessage.ObjectSnapshot, clientId, writer,
                            BpfNetSend.ReliableState);
                    }
                }
                catch (Exception e)
                {
                    BpfNetLog.Warning(LogTag, "object_snapshot_failed", e.Message);
                    return;
                }
            }
        }

        private void SendInteractiveSnapshotSectionsTo(ulong clientId, string snapshotId, int version)
        {
            List<BpfInteractiveObject> objects = BpfInteractiveRegistry.SnapshotObjects();
            List<BpfInteractiveSnapshotItem> items = new List<BpfInteractiveSnapshotItem>(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                BpfInteractiveObject obj = objects[i];
                if (obj == null)
                {
                    continue;
                }

                obj.GetNetworkPose(out Vector3 localPos, out Quaternion localRot, out bool ignoredHeld,
                    out ulong ignoredOwner, out uint ignoredSeq, out byte ignoredFlags);
                string key = obj.ObjectId.ToString();
                ulong owner;
                bool held = authority.Claims.TryGetOwner(key, out owner);
                uint seq = 0;
                byte flags = held ? BpfInteractivePoseFlags.Held : BpfInteractivePoseFlags.None;
                BpfContinuousChannelTable.ChannelState channelState;
                if (continuousTable.TryGet(key, out channelState))
                {
                    seq = channelState.authoritySeq;
                    if (channelState.locked)
                    {
                        flags |= BpfInteractivePoseFlags.Locked;
                    }
                }

                BpfSessionTransform sessionTransform = BpfSessionCalibration.LocalTransform;
                Vector3 sessionPos = sessionTransform.valid
                    ? sessionTransform.ApplyToPosition(localPos)
                    : localPos;
                Quaternion sessionRot = sessionTransform.valid
                    ? sessionTransform.ApplyToRotation(localRot)
                    : localRot;
                items.Add(new BpfInteractiveSnapshotItem
                {
                    id = obj.ObjectId,
                    posX = sessionPos.x,
                    posY = sessionPos.y,
                    posZ = sessionPos.z,
                    rotX = sessionRot.x,
                    rotY = sessionRot.y,
                    rotZ = sessionRot.z,
                    rotW = sessionRot.w,
                    held = held,
                    ownerClientId = owner,
                    seq = seq,
                    flags = flags,
                });
            }

            const int maxItems = 16;
            int partCount = Mathf.Max(1, Mathf.CeilToInt(items.Count / (float)maxItems));
            for (int part = 0; part < partCount; part++)
            {
                int start = part * maxItems;
                int count = Mathf.Min(maxItems, Mathf.Max(0, items.Count - start));
                BpfInteractiveRegistry.SendSnapshotPart(clientId, sessionEpoch, snapshotId, version,
                    part, partCount, items, start, count);
            }
        }

        /// <summary>Host 收到 Client 的完整快照请求（兼容旧调用）。</summary>
        public void HandleClientSnapshotRequest(ulong senderClientId, int lastAppliedVersion, bool isReconnect)
        {
            HandleClientSnapshotRequestPayload(senderClientId, new BpfSnapshotRequestPayload
            {
                epoch = sessionEpoch,
                appliedStateVersion = lastAppliedVersion,
                stateHash = 0,
                isReconnect = isReconnect,
                reason = isReconnect ? BpfSnapshotRequestReason.Initial : BpfSnapshotRequestReason.Desync,
            });
        }

        public void HandleClientSnapshotRequestPayload(ulong senderClientId,
            BpfSnapshotRequestPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            // 普通补快照/失步请求不释放占用、不清请求去重窗口；这些只在真正断线时处理。
            BpfNetLog.Info(LogTag, "snapshot_requested_by_client",
                "client=" + senderClientId + " lastApplied=" + payload.appliedStateVersion
                + " reason=" + payload.reason);
            if (hostSyncTracker.Contains(senderClientId))
            {
                hostSyncTracker.ClearSnapshot(senderClientId);
            }

            SendFullSnapshotTo(senderClientId);
        }

        // ------------------------------------------------------------ Client 快照请求

        private void TickClientSnapshotRequest(BpfNetworkBootstrap boot)
        {
            if (clientSnapshotReady)
            {
                return;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < nextSnapshotRequestTime)
            {
                return;
            }

            BpfLanNetworkSettings settings = boot.Settings;
            nextSnapshotRequestTime = now + settings.EffectiveSnapshotRetrySeconds;
            NetworkManager manager = boot.NetworkManager;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            snapshotRequestCount++;
            byte reason = lastSnapshotRequestReason;
            if (snapshotRequestCount == 1)
            {
                reason = BpfSnapshotRequestReason.Initial;
            }
            else if (snapshotBuffer.IsStaging)
            {
                reason = BpfSnapshotRequestReason.SnapshotTimeout;
            }

            try
            {
                BpfSnapshotRequestPayload payload = new BpfSnapshotRequestPayload
                {
                    epoch = sessionEpoch,
                    appliedStateVersion = appliedStateVersion,
                    stateHash = appliedStateHash,
                    isReconnect = snapshotRequestCount > 1,
                    reason = reason,
                };
                using (FastBufferWriter writer = new FastBufferWriter(64, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.SessionSnapshotRequest, writer,
                        BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "snapshot_requested",
                    "已请求会话快照（第 " + snapshotRequestCount + " 次，reason=" + reason + "）");
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_request_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ Client 状态接收

        private bool LatchHostEpoch(int epoch)
        {
            if (epoch <= 0)
            {
                return true;
            }

            if (sessionEpoch == 0)
            {
                sessionEpoch = epoch;
                return true;
            }

            return sessionEpoch == epoch;
        }

        public void HandleTopicStatePayload(BpfTopicStatePayload payload)
        {
            if (payload.isSnapshot)
            {
                if (!LatchHostEpoch(payload.sessionEpoch))
                {
                    return;
                }

                string snapshotId = payload.snapshotId.ToString();
                if (!snapshotBuffer.Matches(snapshotId, payload.sessionEpoch, payload.stateVersion))
                {
                    return;
                }

                stagedSnapshotTopic = payload;
                hasStagedSnapshotTopic = true;
                bool sectionComplete;
                snapshotBuffer.AcceptSectionPart(BpfSnapshotSections.Topic, 0, 1, out sectionComplete);
                TryApplyStagedSnapshot();
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                RunOrDefer(() => HandleTopicStatePayload(payload));
                return;
            }

            if (!LatchHostEpoch(payload.sessionEpoch) ||
                (payload.sessionEpoch != 0 && payload.sessionEpoch != sessionEpoch))
            {
                return;
            }

            if (payload.stateVersion > 0 && payload.stateVersion < remoteTopicContentVersion)
            {
                return;
            }

            remoteTopicState = payload;
            hasRemoteTopicState = true;
            remoteTopicPendingApply = true;
        }

        public void HandleCollaborationStatePayload(BpfCollaborationStatePayload payload)
        {
            if (payload.isSnapshotPart)
            {
                if (!LatchHostEpoch(payload.sessionEpoch))
                {
                    return;
                }

                string partSnapshotId = payload.snapshotId.ToString();
                if (!snapshotBuffer.Matches(partSnapshotId, payload.sessionEpoch, payload.stateVersion))
                {
                    return;
                }

                string snapshotId;
                string ignoredModule;
                string stateJson;
                if (!snapshotAssembler.Collect(payload, out snapshotId, out ignoredModule, out stateJson))
                {
                    return; // 未收齐不应用半套状态。
                }

                stagedSnapshotModules = BpfCollabJson.Parse(stateJson);
                bool sectionComplete;
                snapshotBuffer.AcceptSectionPart(BpfSnapshotSections.Modules, 0, 1,
                    out sectionComplete);
                TryApplyStagedSnapshot();
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                RunOrDefer(() => HandleCollaborationStatePayload(payload));
                return;
            }

            if (!LatchHostEpoch(payload.sessionEpoch) ||
                (payload.sessionEpoch != 0 && payload.sessionEpoch != sessionEpoch))
            {
                return;
            }

            if (payload.stateVersion < appliedStateVersion)
            {
                return;
            }

            if (payload.snapshotCount > 1 && !string.IsNullOrEmpty(payload.snapshotId.ToString()))
            {
                string snapshotId;
                string moduleKey;
                string stateJson;
                if (!liveAssembler.Collect(payload, out snapshotId, out moduleKey, out stateJson))
                {
                    if (!liveChunkMeta.ContainsKey(payload.snapshotId.ToString()))
                    {
                        liveChunkMeta[payload.snapshotId.ToString()] = new LiveChunkMeta
                        {
                            nodeName = payload.nodeName.ToString(),
                            moduleKey = payload.moduleKey.ToString(),
                            stateVersion = payload.stateVersion,
                        };
                    }

                    return;
                }

                LiveChunkMeta meta;
                if (!liveChunkMeta.TryGetValue(snapshotId, out meta))
                {
                    meta = new LiveChunkMeta
                    {
                        nodeName = payload.nodeName.ToString(),
                        moduleKey = payload.moduleKey.ToString(),
                        stateVersion = payload.stateVersion,
                    };
                }

                liveChunkMeta.Remove(snapshotId);
                ApplyLiveModuleState(meta.nodeName, meta.moduleKey, stateJson, meta.stateVersion);
                return;
            }

            ApplyLiveModuleState(payload.nodeName.ToString(), payload.moduleKey.ToString(),
                payload.stateJson.ToString(), payload.stateVersion);
        }

        private void ApplyLiveModuleState(string nodeName, string moduleKey, string stateJson, int version)
        {
            if (!string.IsNullOrEmpty(moduleKey))
            {
                pendingModuleRetries.Remove(
                    BpfCollaborationAuthority.ModuleStateKey(nodeName, moduleKey));
            }

            if (!ApplyRemoteModuleState(nodeName, moduleKey, stateJson, version, false))
            {
                byte reason = lastSnapshotRequestReason != BpfSnapshotRequestReason.Initial
                    ? lastSnapshotRequestReason
                    : BpfSnapshotRequestReason.ApplyFailed;
                RequestSnapshotNow(reason);
            }
        }

        // ------------------------------------------------------------ 客户端快照事务

        private void ClearSnapshotStage()
        {
            snapshotBuffer.Cancel();
            snapshotAssembler.Reset();
            hasStagedSnapshotTopic = false;
            stagedSnapshotTopic = default;
            stagedSnapshotModules = null;
            stagedSnapshotRacks.Clear();
            stagedSnapshotObjects.Clear();
            stagedSnapshotInteractive.Clear();
            hasSnapshotCommit = false;
            stagedSnapshotCommit = default;
            nextSnapshotApplyTime = 0f;
            snapshotApplyFailureCount = 0;
        }

        public void HandleSnapshotManifestPayload(BpfSnapshotManifestPayload payload)
        {
            if (!LatchHostEpoch(payload.epoch))
            {
                return;
            }

            string snapshotId = payload.snapshotId.ToString();
            if (snapshotBuffer.IsStaging && snapshotBuffer.Matches(snapshotId, payload.epoch,
                payload.stateVersion))
            {
                return;
            }

            if (payload.stateVersion < appliedStateVersion)
            {
                return;
            }

            ClearSnapshotStage();
            pendingModuleRetries.Clear();
            nextPendingModuleRetryTime = 0f;
            if (!snapshotBuffer.Begin(snapshotId, payload.epoch, payload.stateVersion, payload.stateHash,
                payload.sectionMask))
            {
                return;
            }

            snapshotStageSince = Time.unscaledTime;
            clientSnapshotReady = false;
            clientSyncHealthy = false;
            hasPendingCommit = false;
            BpfNetLog.Info(LogTag, "snapshot_applying",
                "开始接收快照 v" + payload.stateVersion + " id=" + snapshotId
                + " mask=" + payload.sectionMask);
        }

        public void HandleObjectSnapshotSection(int epoch, string snapshotId, int version,
            int partIndex, int partCount, List<BpfObjectState> items)
        {
            if (!LatchHostEpoch(epoch) ||
                !snapshotBuffer.Matches(snapshotId, epoch, version))
            {
                return;
            }

            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    stagedSnapshotObjects[items[i].id] = items[i];
                }
            }

            bool complete;
            snapshotBuffer.AcceptSectionPart(BpfSnapshotSections.Objects, partIndex, partCount,
                out complete);
            TryApplyStagedSnapshot();
        }

        public void HandleInteractiveSnapshotSection(int epoch, string snapshotId, int version,
            int partIndex, int partCount, List<BpfInteractiveSnapshotItem> items)
        {
            if (!LatchHostEpoch(epoch) ||
                !snapshotBuffer.Matches(snapshotId, epoch, version))
            {
                return;
            }

            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    stagedSnapshotInteractive[items[i].id] = items[i];
                }
            }

            bool complete;
            snapshotBuffer.AcceptSectionPart(BpfSnapshotSections.Interactive, partIndex, partCount,
                out complete);
            TryApplyStagedSnapshot();
        }

        public void HandleRackSnapshotSection(int epoch, string snapshotId, int version,
            int partIndex, int partCount, List<BpfRackAssemblyEntityPayload> items)
        {
            if (!LatchHostEpoch(epoch) ||
                !snapshotBuffer.Matches(snapshotId, epoch, version))
            {
                return;
            }

            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    stagedSnapshotRacks[items[i].runtimeInstanceId] = items[i];
                }
            }

            bool complete;
            snapshotBuffer.AcceptSectionPart(BpfSnapshotSections.Racks, partIndex, partCount,
                out complete);
            TryApplyStagedSnapshot();
        }

        public void HandleStateCommitPayload(BpfStateCommitPayload payload)
        {
            if (payload.isSnapshot)
            {
                if (!LatchHostEpoch(payload.epoch))
                {
                    return;
                }

                string snapshotId = payload.snapshotId.ToString();
                if (!snapshotBuffer.IsStaging ||
                    !snapshotBuffer.Matches(snapshotId, payload.epoch, payload.stateVersion))
                {
                    return;
                }

                if (payload.stateHash != snapshotBuffer.StateHash)
                {
                    FailSnapshot(BpfSnapshotRequestReason.HashMismatch, "快照 Commit 哈希与清单不一致");
                    return;
                }

                stagedSnapshotCommit = payload;
                hasSnapshotCommit = true;
                TryApplyStagedSnapshot();
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                RunOrDefer(() => HandleStateCommitPayload(payload));
                return;
            }

            if (!LatchHostEpoch(payload.epoch) ||
                (payload.epoch != 0 && payload.epoch != sessionEpoch))
            {
                return;
            }

            if (payload.stateVersion < appliedStateVersion)
            {
                return;
            }

            if (payload.stateVersion == appliedStateVersion && payload.stateHash == appliedStateHash)
            {
                SendStateAck(false);
                return;
            }

            pendingCommit = payload;
            hasPendingCommit = true;
            pendingCommitSince = Time.unscaledTime;
            TryProcessPendingCommit();
        }

        private void TryProcessPendingCommit()
        {
            if (!hasPendingCommit || !clientSnapshotReady || IsClientSnapshotStaging)
            {
                return;
            }

            ApplyPendingRemoteTopic();
            if (hasRemoteTopicState && remoteTopicPendingApply)
            {
                return;
            }

            BpfStateCommitPayload commit = pendingCommit;
            ulong localHash = ComputeClientStateHash(commit.stateVersion);
            if (localHash != commit.stateHash)
            {
                BpfNetLog.Warning(LogTag, "hash_mismatch",
                    "live v" + commit.stateVersion + " local=" + localHash + " host=" + commit.stateHash);
                hasPendingCommit = false;
                RequestSnapshotNow(BpfSnapshotRequestReason.HashMismatch);
                return;
            }

            appliedStateVersion = commit.stateVersion;
            appliedStateHash = commit.stateHash;
            hasPendingCommit = false;
            lastAuthoritativeReceiveTime = Time.unscaledTime;
            heartbeatAheadSince = -1f;
            SendStateAck(false);
        }

        private ulong ComputeClientStateHash(int version)
        {
            List<BpfModuleStateRecord> records = BuildModuleRecordsFromCache(lastModuleStates);
            return BpfSyncHash.ComputeNormalized(version, remoteTopicSnapshot, records,
                BuildClientHashObjects());
        }

        private List<BpfObjectState> BuildClientHashObjects()
        {
            Dictionary<string, BpfObjectState> byKey =
                new Dictionary<string, BpfObjectState>(StringComparer.Ordinal);
            List<BpfObjectState> states = BpfObjectStateRegistry.Snapshot();
            for (int i = 0; i < states.Count; i++)
            {
                byKey[states[i].id.ToString()] = states[i];
            }

            foreach (KeyValuePair<string, ulong> claim in localClaims.All)
            {
                if (claim.Value == 0 || string.IsNullOrEmpty(claim.Key))
                {
                    continue;
                }

                BpfObjectState state;
                if (byKey.TryGetValue(claim.Key, out state))
                {
                    state.used = true;
                    state.ownerClientId = claim.Value;
                    byKey[claim.Key] = state;
                    continue;
                }

                BpfInteractiveObject obj = FindInteractiveObjectByKey(claim.Key);
                if (obj != null)
                {
                    byKey[claim.Key] = new BpfObjectState
                    {
                        id = obj.ObjectId,
                        used = true,
                        ownerClientId = claim.Value,
                    };
                }
            }

            return new List<BpfObjectState>(byKey.Values);
        }

        private static List<BpfModuleStateRecord> BuildModuleRecordsFromCache(
            Dictionary<string, string> map)
        {
            List<BpfModuleStateRecord> records = new List<BpfModuleStateRecord>();
            if (map == null)
            {
                return records;
            }

            foreach (KeyValuePair<string, string> pair in map)
            {
                int separator = pair.Key.IndexOf('|');
                if (separator <= 0)
                {
                    continue;
                }

                records.Add(new BpfModuleStateRecord
                {
                    nodeName = pair.Key.Substring(0, separator),
                    moduleKey = pair.Key.Substring(separator + 1),
                    stateJson = pair.Value ?? string.Empty,
                });
            }

            return records;
        }

        private ulong ComputeStagedSnapshotHash(BpfTopicStatePayload topic,
            Dictionary<string, string> modules, List<BpfObjectState> objects,
            List<BpfInteractiveSnapshotItem> interactive)
        {
            List<BpfModuleStateRecord> records = BuildModuleRecordsFromCache(modules);
            Dictionary<BpfObjectId, BpfObjectState> merged =
                new Dictionary<BpfObjectId, BpfObjectState>();
            if (objects != null)
            {
                for (int i = 0; i < objects.Count; i++)
                {
                    BpfObjectState state = objects[i];
                    merged[state.id] = state;
                }
            }

            if (interactive != null)
            {
                for (int i = 0; i < interactive.Count; i++)
                {
                    BpfInteractiveSnapshotItem item = interactive[i];
                    BpfObjectState state;
                    if (!merged.TryGetValue(item.id, out state))
                    {
                        state = new BpfObjectState
                        {
                            id = item.id,
                            used = item.held,
                            ownerClientId = item.held ? item.ownerClientId : 0,
                        };
                        merged[item.id] = state;
                        continue;
                    }

                    if (item.held)
                    {
                        state.used = true;
                        state.ownerClientId = item.ownerClientId;
                        merged[item.id] = state;
                    }
                }
            }

            return BpfSyncHash.ComputeNormalized(topic.stateVersion, BpfTopicSnapshot.FromPayload(topic),
                records, new List<BpfObjectState>(merged.Values));
        }

        private void TryApplyStagedSnapshot()
        {
            if (!snapshotBuffer.IsStaging || !hasSnapshotCommit)
            {
                return;
            }

            BpfStateCommitPayload commit = stagedSnapshotCommit;
            if (!snapshotBuffer.Matches(commit.snapshotId.ToString(), commit.epoch, commit.stateVersion))
            {
                return;
            }

            if (!snapshotBuffer.HasAllSections || !hasStagedSnapshotTopic ||
                stagedSnapshotModules == null)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < nextSnapshotApplyTime)
            {
                return;
            }

            List<BpfObjectState> objects = new List<BpfObjectState>(stagedSnapshotObjects.Values);
            List<BpfInteractiveSnapshotItem> interactive =
                new List<BpfInteractiveSnapshotItem>(stagedSnapshotInteractive.Values);
            ulong localHash = ComputeStagedSnapshotHash(stagedSnapshotTopic, stagedSnapshotModules,
                objects, interactive);
            if (localHash != commit.stateHash)
            {
                FailSnapshot(BpfSnapshotRequestReason.HashMismatch,
                    "快照哈希不一致 local=" + localHash + " host=" + commit.stateHash);
                return;
            }

            bool applied = ApplyStagedSnapshot(commit, objects, interactive);
            if (!applied)
            {
                nextSnapshotApplyTime = now + SnapshotApplyRetryDelay;
                BpfLanNetworkSettings settings = ResolveSettings();
                if (now - snapshotStageSince > settings.EffectiveSnapshotRetrySeconds)
                {
                    FailSnapshot(BpfSnapshotRequestReason.ApplyFailed, "快照应用超时");
                }

                return;
            }

            remoteTopicSnapshot = BpfTopicSnapshot.FromPayload(stagedSnapshotTopic);
            remoteTopicContentVersion = commit.stateVersion;
            hasRemoteTopicState = false;
            remoteTopicPendingApply = false;
            appliedStateVersion = commit.stateVersion;
            appliedStateHash = commit.stateHash;
            hasPendingCommit = false;
            ClearSnapshotStage();
            clientSnapshotReady = true;
            clientSyncHealthy = true;
            lastAuthoritativeReceiveTime = now;
            nextSnapshotRequestTime = 0f;
            snapshotRequestCount = 0;
            lastSnapshotRequestReason = BpfSnapshotRequestReason.Initial;
            heartbeatAheadSince = -1f;
            SendStateAck(true);
            BpfNetLog.Info(LogTag, "snapshot_applied",
                "已原子应用完整快照 v" + commit.stateVersion + " modules=" + lastModuleStates.Count);
            FlushDeferredClientActions();
        }

        private bool ApplyStagedSnapshot(BpfStateCommitPayload commit, List<BpfObjectState> objects,
            List<BpfInteractiveSnapshotItem> interactive)
        {
            if (!TryApplyRemoteTopicPayload(stagedSnapshotTopic, false, false, commit.stateVersion))
            {
                snapshotApplyFailureCount++;
                return false;
            }

            BpfInteractiveRegistry.RescanActiveSceneObjects();

            BpfObjectStateRegistry.ApplySnapshot(objects);
            localClaims.Clear();
            for (int i = 0; i < objects.Count; i++)
            {
                BpfObjectState state = objects[i];
                if (state.used)
                {
                    localClaims.SetOwner(state.id.ToString(), state.ownerClientId);
                }
            }

            List<BpfRackAssemblyEntityPayload> racks =
                new List<BpfRackAssemblyEntityPayload>(stagedSnapshotRacks.Values);
            BpfRackAssemblyNetwork.ApplySnapshotEntities(racks);

            BpfInteractiveRegistry.ApplySnapshotItems(interactive);
            for (int i = 0; i < interactive.Count; i++)
            {
                BpfInteractiveSnapshotItem item = interactive[i];
                string key = item.id.ToString();
                continuousTable.SeedFromSnapshot(key, commit.epoch, item.seq,
                    (item.flags & BpfInteractivePoseFlags.Locked) != 0);
                if (item.held && item.ownerClientId != 0)
                {
                    localClaims.SetOwner(key, item.ownerClientId);
                    BpfObjectState existing;
                    int value = BpfObjectStateRegistry.TryGet(item.id, out existing)
                        ? existing.value
                        : 0;
                    BpfObjectStateRegistry.Set(item.id, true, item.ownerClientId, value);
                }
                else
                {
                    localClaims.SetOwner(key, 0);
                }
            }

            List<string> keys = new List<string>(stagedSnapshotModules.Keys);
            keys.Sort(StringComparer.Ordinal);
            Dictionary<string, string> nextStates = new Dictionary<string, string>(StringComparer.Ordinal);
            List<PendingModuleRetry> failedActive = new List<PendingModuleRetry>();
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                int separator = key.IndexOf('|');
                if (separator <= 0)
                {
                    continue;
                }

                string nodeName = key.Substring(0, separator);
                string moduleKey = key.Substring(separator + 1);
                string stateJson = BpfCollabJson.NormalizeState(stagedSnapshotModules[key]);
                bool applied = ApplyRemoteModuleState(nodeName, moduleKey, stateJson,
                    commit.stateVersion, true);
                if (!applied)
                {
                    bool activeNode = string.Equals(BpfStepAuthority.ActiveNodeName(), nodeName,
                        StringComparison.Ordinal);
                    if (activeNode)
                    {
                        failedActive.Add(new PendingModuleRetry
                        {
                            nodeName = nodeName,
                            moduleKey = moduleKey,
                            stateJson = stateJson,
                            stateVersion = commit.stateVersion,
                        });
                        BpfNetLog.Warning(LogTag, "snapshot_module_failed",
                            "node=" + nodeName + " module=" + moduleKey
                            + " v=" + commit.stateVersion + " attempt=" + snapshotApplyFailureCount);
                    }
                    else
                    {
                        BpfNetLog.Info(LogTag, "snapshot_module_ignored",
                            "非活动节点模块应用失败，已跳过：node=" + nodeName
                            + " module=" + moduleKey + " v=" + commit.stateVersion);
                    }
                }

                nextStates[key] = stateJson;
            }

            lastModuleStates.Clear();
            foreach (KeyValuePair<string, string> pair in nextStates)
            {
                lastModuleStates[pair.Key] = pair.Value;
            }

            if (failedActive.Count > 0)
            {
                snapshotApplyFailureCount++;
                if (snapshotApplyFailureCount <= 5)
                {
                    return false;
                }

                for (int i = 0; i < failedActive.Count; i++)
                {
                    PendingModuleRetry retry = failedActive[i];
                    string retryKey = BpfCollaborationAuthority.ModuleStateKey(
                        retry.nodeName, retry.moduleKey);
                    pendingModuleRetries[retryKey] = retry;
                    int appliedVersion;
                    appliedModuleVersions.TryGetValue(retryKey, out appliedVersion);
                    appliedModuleVersions[retryKey] = Mathf.Max(commit.stateVersion, appliedVersion);
                }

                BpfNetLog.Warning(LogTag, "snapshot_degraded",
                    "快照连续失败超过 5 次，已降级就绪并保留 " + failedActive.Count
                    + " 个活动模块后台重试 v" + commit.stateVersion);
                return true;
            }

            snapshotApplyFailureCount = 0;
            pendingModuleRetries.Clear();
            return true;
        }

        private void TickPendingModuleRetries()
        {
            if (pendingModuleRetries.Count == 0)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < nextPendingModuleRetryTime)
            {
                return;
            }

            nextPendingModuleRetryTime = now + 1f;
            List<string> keys = new List<string>(pendingModuleRetries.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                PendingModuleRetry retry;
                if (!pendingModuleRetries.TryGetValue(key, out retry))
                {
                    continue;
                }

                if (ApplyRemoteModuleState(retry.nodeName, retry.moduleKey, retry.stateJson,
                        retry.stateVersion, true))
                {
                    pendingModuleRetries.Remove(key);
                    BpfNetLog.Info(LogTag, "snapshot_module_retry_applied",
                        "失败模块重试成功：node=" + retry.nodeName + " module=" + retry.moduleKey);
                }
                else
                {
                    retry.lastAttemptTime = now;
                }
            }
        }

        private void FailSnapshot(byte reason, string detail)
        {
            BpfNetLog.Warning(LogTag, "snapshot_failed",
                "reason=" + reason + " snapshot=" + snapshotBuffer.SnapshotId
                + " v=" + snapshotBuffer.StateVersion + " " + detail);
            ClearSnapshotStage();
            RequestSnapshotNow(reason);
        }

        public void RequestSnapshotNow(byte reason)
        {
            if (clientSnapshotReady && reason != BpfSnapshotRequestReason.SceneReady &&
                reason != BpfSnapshotRequestReason.HashMismatch)
            {
                BpfNetLog.Info(LogTag, "state_desync", "reason=" + reason);
            }

            lastSnapshotRequestReason = reason;
            clientSnapshotReady = false;
            clientSyncHealthy = false;
            nextSnapshotRequestTime = 0f;
            hasPendingCommit = false;
        }

        private void RunOrDefer(Action action)
        {
            if (action == null)
            {
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                if (deferredClientActions.Count >= 256)
                {
                    deferredClientActions.RemoveAt(0);
                }

                deferredClientActions.Add(action);
                return;
            }

            action();
        }

        private void FlushDeferredClientActions()
        {
            if (deferredClientActions.Count == 0)
            {
                return;
            }

            List<Action> actions = new List<Action>(deferredClientActions);
            deferredClientActions.Clear();
            for (int i = 0; i < actions.Count; i++)
            {
                try
                {
                    actions[i]();
                }
                catch (Exception e)
                {
                    BpfNetLog.Warning(LogTag, "deferred_apply_failed", e.Message);
                }
            }
        }

        public void HandleSyncHeartbeatPayload(BpfSyncHeartbeatPayload payload)
        {
            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                return;
            }

            if (!LatchHostEpoch(payload.epoch) || payload.epoch != sessionEpoch)
            {
                return;
            }

            float now = Time.unscaledTime;
            lastHeartbeatTime = now;
            lastHeartbeatVersion = payload.stateVersion;
            lastHeartbeatHash = payload.stateHash;
            lastAuthoritativeReceiveTime = now;

            if (payload.stateVersion > appliedStateVersion)
            {
                if (heartbeatAheadSince < 0f)
                {
                    heartbeatAheadSince = now;
                }
            }
            else
            {
                heartbeatAheadSince = -1f;
                if (payload.stateVersion == appliedStateVersion &&
                    payload.stateHash != appliedStateHash &&
                    !hasPendingCommit && !(hasRemoteTopicState && remoteTopicPendingApply))
                {
                    RequestSnapshotNow(BpfSnapshotRequestReason.HashMismatch);
                }
            }
        }

        private void TickClientHealth(BpfNetworkBootstrap boot)
        {
            float now = Time.unscaledTime;
            BpfLanNetworkSettings settings = boot.Settings;
            float timeout = settings.EffectiveDesyncTimeoutSeconds;
            if (!clientSnapshotReady)
            {
                if ((snapshotBuffer.IsStaging || hasSnapshotCommit) &&
                    now - snapshotStageSince > settings.EffectiveSnapshotRetrySeconds)
                {
                    FailSnapshot(BpfSnapshotRequestReason.SnapshotTimeout, "快照分片超时");
                }

                return;
            }

            if (hasPendingCommit && now - pendingCommitSince > timeout)
            {
                RequestSnapshotNow(BpfSnapshotRequestReason.Desync);
                return;
            }

            if (lastAuthoritativeReceiveTime > 0f &&
                now - lastAuthoritativeReceiveTime > timeout)
            {
                BpfNetLog.Warning(LogTag, "state_desync",
                    "超过 " + timeout + "s 未收到有效权威状态");
                RequestSnapshotNow(BpfSnapshotRequestReason.Desync);
                return;
            }

            if (lastHeartbeatVersion > appliedStateVersion && heartbeatAheadSince >= 0f &&
                now - heartbeatAheadSince > HeartbeatDesyncGrace &&
                !hasPendingCommit && !(hasRemoteTopicState && remoteTopicPendingApply))
            {
                RequestSnapshotNow(BpfSnapshotRequestReason.Desync);
                return;
            }

            if (now >= nextAckTime)
            {
                nextAckTime = now + Mathf.Max(0.5f, timeout);
                SendStateAck(false);
            }
        }

        private void SendStateAck(bool snapshotReady)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || manager.IsServer)
            {
                return;
            }

            if (lastAckSentVersion == appliedStateVersion &&
                lastAckSentHash == appliedStateHash && !snapshotReady)
            {
                // 心跳周期 Ack 仍发送，供 Host 判断链路存活。
            }

            BpfStateAckPayload ack = new BpfStateAckPayload
            {
                clientId = manager.LocalClientId,
                epoch = sessionEpoch,
                appliedStateVersion = appliedStateVersion,
                stateHash = appliedStateHash,
                snapshotReady = snapshotReady || clientSnapshotReady,
                nodeName = BpfCollabText.To64(remoteTopicSnapshot.nodeName),
                topicName = BpfCollabText.To64(remoteTopicSnapshot.topicName),
            };
            lastAckSentVersion = appliedStateVersion;
            lastAckSentHash = appliedStateHash;
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(ack);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.StateAck, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "state_ack_failed", e.Message);
            }
        }

        public void HandleHostStateAck(ulong senderClientId, BpfStateAckPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            if (!hostSyncTracker.Contains(senderClientId))
            {
                hostSyncTracker.OnConnected(senderClientId, Time.unscaledTime);
            }

            ulong currentHash = ComputeHostStateHash();
            BpfHostAckResult result = hostSyncTracker.OnAck(senderClientId, payload.epoch,
                payload.appliedStateVersion, payload.stateHash, payload.snapshotReady,
                sessionEpoch, authority.StateVersion, currentHash, Time.unscaledTime);
            if (result == BpfHostAckResult.LaggingVersion ||
                result == BpfHostAckResult.HashMismatch)
            {
                BpfNetLog.Info(LogTag, "state_ack_mismatch",
                    "client=" + senderClientId + " result=" + result
                    + " ack=" + payload.appliedStateVersion + " current=" + authority.StateVersion);
                SendFullSnapshotTo(senderClientId);
            }
            else if (result == BpfHostAckResult.Ok)
            {
                hostSyncTracker.ClearSnapshot(senderClientId);
            }
        }

        private BpfLanNetworkSettings ResolveSettings()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot != null && boot.Settings != null)
            {
                return boot.Settings;
            }

            return BpfLanNetworkSettings.Resolve(null);
        }

        private void ApplyPendingRemoteTopic()
        {
            if (!hasRemoteTopicState || !remoteTopicPendingApply)
            {
                return;
            }

            if (TryApplyRemoteTopicPayload(remoteTopicState, true, true, remoteTopicState.stateVersion))
            {
                hasRemoteTopicState = false;
                remoteTopicPendingApply = false;
            }
        }

        private bool TryApplyRemoteTopicPayload(BpfTopicStatePayload payload, bool reapplyCachedModules,
            bool setContentState, int contentVersion)
        {
            string nodeName = payload.nodeName.ToString();
            string topicName = payload.topicName.ToString();

            if (!string.IsNullOrEmpty(topicName))
            {
                PanelTopicBase active = BpfStepAuthority.ResolveActiveTopicPanel();
                bool mismatch = active == null || active.datas == null ||
                    active.datas.name != topicName ||
                    (active.controlPlane != null && active.controlPlane.datas != null &&
                     active.controlPlane.datas.name != nodeName);
                if (mismatch)
                {
                    if (!TrySwitchRemoteFlow(nodeName, topicName))
                    {
                        return false;
                    }
                }
            }

            PanelTopicBase panel = BpfStepAuthority.ResolveActiveTopicPanel();
            if (panel == null || panel.datas == null)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(topicName) && panel.datas.name != topicName)
            {
                return false;
            }

            // 切题后新建的面板 Start 在下一帧才执行，topicData / 序号尚未就绪。
            // 此时若继续应用，ApplyNetworkState 会静默丢弃这次状态；返回 false
            // 让 ApplyPendingRemoteTopic / 快照事务下一帧重试，避免客户端停在旧步骤。
            if (!panel.IsNetworkStateReady)
            {
                return false;
            }

            string formValues = payload.formValues.ToString();
            string specialState = payload.specialState.ToString();

            BpfStepAuthority.SetRemoteApplying(true);
            try
            {
                panel.ApplyNetworkState(
                    payload.stepIndex,
                    payload.haveScore,
                    payload.errorNum,
                    payload.isSubmit,
                    payload.selection.ToString(),
                    formValues,
                    specialState);
            }
            finally
            {
                BpfStepAuthority.SetRemoteApplying(false);
            }

            if (!string.IsNullOrEmpty(specialState))
            {
                ApplyCurrentModuleSpecialState(nodeName, specialState, payload.stateVersion);
            }

            if (reapplyCachedModules)
            {
                // 题目步骤刚应用时客户端步骤脚本可能重置了专用状态；
                // 用最近一次 Host 广播的模块状态重新校正当前节点模块。
                List<string> keys = new List<string>(lastModuleStates.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    int separator = key.IndexOf('|');
                    if (separator <= 0) continue;
                    string cachedNode = key.Substring(0, separator);
                    if (!string.IsNullOrEmpty(nodeName) && cachedNode != nodeName) continue;
                    string moduleKey = key.Substring(separator + 1);
                    ApplyRemoteModuleState(cachedNode, moduleKey, lastModuleStates[key],
                        contentVersion, true);
                }
            }

            if (setContentState)
            {
                remoteTopicSnapshot = BpfTopicSnapshot.FromPayload(payload);
                remoteTopicContentVersion = Mathf.Max(remoteTopicContentVersion, contentVersion);
            }

            return true;
        }

        /// <summary>
        /// Client 按 Host 权威节点/题目切换。调用前会设置 IsRemoteApplying，
        /// 避免本机脚本把远端应用误判为用户本地操作。
        /// </summary>
        public bool TrySwitchRemoteFlow(string nodeName, string topicName)
        {
            if (string.IsNullOrEmpty(topicName))
            {
                return false;
            }

            BpfStepAuthority.SetRemoteApplying(true);
            try
            {
                NodePanelBase node = FindNodePanel(nodeName);
                if (node == null && !string.IsNullOrEmpty(nodeName) && TexCore_PlaneManager.self != null)
                {
                    string url = ResolveNodeUrl(nodeName);
                    if (!string.IsNullOrEmpty(url))
                    {
                        TexCore_PlaneManager.self.ShowPlane(nodeName, url, true);
                        node = FindNodePanel(nodeName);
                    }
                }

                if (node == null)
                {
                    WarnSwitchThrottled("找不到节点面板：" + nodeName);
                    return false;
                }

                if (!node.isActiveAndEnabled)
                {
                    if (node.datas != null && TexCore_PlaneManager.self != null)
                    {
                        string url = node.datas.GetUrl();
                        if (!string.IsNullOrEmpty(url))
                        {
                            TexCore_PlaneManager.self.ShowPlane(nodeName, url, true);
                            node = FindNodePanel(nodeName);
                        }
                    }

                    if (node != null && !node.isActiveAndEnabled)
                    {
                        node.gameObject.SetActive(true);
                    }
                }

                if (node == null || !node.isActiveAndEnabled)
                {
                    WarnSwitchThrottled("节点尚未激活：" + nodeName);
                    return false;
                }

                if (node.activeChild != null && node.activeChild.datas != null &&
                    node.activeChild.datas.name == topicName)
                {
                    return true;
                }

                try
                {
                    node.LoadChild(topicName);
                }
                catch (Exception e)
                {
                    WarnSwitchThrottled("切换题目失败 " + nodeName + "/" + topicName + "：" + e.Message);
                    return false;
                }

                return node.activeChild != null && node.activeChild.datas != null &&
                    node.activeChild.datas.name == topicName;
            }
            finally
            {
                BpfStepAuthority.SetRemoteApplying(false);
            }
        }

        private void WarnSwitchThrottled(string message)
        {
            if (Time.time < remoteSwitchWarnTime)
            {
                return;
            }

            remoteSwitchWarnTime = Time.time + 1f;
            BpfNetLog.Warning(LogTag, "remote_flow_pending", message);
        }

        private static NodePanelBase FindNodePanel(string nodeName)
        {
            NodePanelBase[] nodes = UnityEngine.Object.FindObjectsOfType<NodePanelBase>(true);
            for (int i = 0; i < nodes.Length; i++)
            {
                NodePanelBase node = nodes[i];
                if (node != null && node.datas != null &&
                    string.Equals(node.datas.name, nodeName, StringComparison.Ordinal))
                {
                    return node;
                }
            }

            return null;
        }

        private static string ResolveNodeUrl(string nodeName)
        {
            try
            {
                if (TexCore_ConfigManager.self != null && TexCore_ConfigManager.self.datas != null &&
                    TexCore_ConfigManager.self.datas.datas != null)
                {
                    string root = TexCore_HeadMenu.self != null ? TexCore_HeadMenu.self.node : null;
                    TexCore_DataClass rootData = !string.IsNullOrEmpty(root)
                        ? TexCore_ConfigManager.self.datas.datas.FindRoot(root)
                        : null;
                    TexCore_DataClass found = rootData != null
                        ? rootData.Find(nodeName)
                        : TexCore_ConfigManager.self.datas.datas.Find(nodeName);
                    if (found != null)
                    {
                        return found.GetUrl();
                    }
                }
            }
            catch (Exception)
            {
                // 运行时节点不存在时回退为空。
            }

            return string.Empty;
        }

        public bool ApplyRemoteModuleState(string nodeName, string moduleKey, string stateJson,
            int stateVersion, bool force)
        {
            if (string.IsNullOrEmpty(moduleKey) || moduleKey == "__snapshot__")
            {
                return false;
            }

            IBpfCollaborativeModule module = BpfCollaborationModuleRegistry.Find(nodeName, moduleKey);
            if (module == null)
            {
                return false;
            }

            string key = BpfCollaborationAuthority.ModuleStateKey(nodeName, moduleKey);
            int appliedVersion = 0;
            bool hasAppliedVersion = appliedModuleVersions.TryGetValue(key, out appliedVersion);
            if (!force && hasAppliedVersion && stateVersion < appliedVersion)
            {
                return false;
            }

            // 同版本重复广播仍应用，保证幂等校正（视觉/输入值可能曾丢失）。

            string normalizedState = BpfCollabJson.NormalizeState(stateJson);
            bool previous = BpfStepAuthority.IsRemoteApplying;
            BpfStepAuthority.SetRemoteApplying(true);
            try
            {
                if (!module.ApplyRemoteState(normalizedState, stateVersion))
                {
                    return false;
                }

                lastModuleStates[key] = normalizedState;
                appliedModuleVersions[key] = Mathf.Max(stateVersion, appliedVersion);
                pendingModuleRetries.Remove(key);
                return true;
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "module_apply_failed",
                    moduleKey + "：" + e.Message);
                return false;
            }
            finally
            {
                BpfStepAuthority.SetRemoteApplying(previous);
            }
        }

        private void ApplyCurrentModuleSpecialState(string nodeName, string specialState, int stateVersion)
        {
            if (string.IsNullOrEmpty(specialState))
            {
                return;
            }

            // 约定 specialState 可带 moduleKey 字段；未指定则广播给当前节点所有模块自行判断。
            string moduleKey = BpfCollabJson.Get(specialState, "moduleKey", string.Empty);
            if (!string.IsNullOrEmpty(moduleKey))
            {
                ApplyRemoteModuleState(nodeName, moduleKey, specialState, stateVersion, false);
                return;
            }

            List<IBpfCollaborativeModule> modules = BpfCollaborationModuleRegistry.Snapshot();
            for (int i = 0; i < modules.Count; i++)
            {
                IBpfCollaborativeModule module = modules[i];
                if (module != null && string.Equals(module.NodeName, nodeName, StringComparison.Ordinal))
                {
                    ApplyRemoteModuleState(nodeName, module.ModuleKey, specialState, stateVersion, false);
                }
            }
        }

        // ------------------------------------------------------------ 连续物体与抓取

        private static BpfInteractiveObject FindInteractiveObject(BpfObjectId id)
        {
            return BpfInteractiveRegistry.Find(id);
        }

        private static BpfInteractiveObject FindInteractiveObjectByKey(string key)
        {
            List<BpfInteractiveObject> objects = BpfInteractiveRegistry.SnapshotObjects();
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i] != null &&
                    string.Equals(objects[i].ObjectId.ToString(), key, StringComparison.Ordinal))
                {
                    return objects[i];
                }
            }

            return null;
        }

        private static Vector3 SessionToLocalPosition(Vector3 session)
        {
            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            return transform.valid ? transform.ApplyInverseToPosition(session) : session;
        }

        private static Quaternion SessionToLocalRotation(Quaternion session)
        {
            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            return transform.valid ? transform.ApplyInverseToRotation(session) : session;
        }

        private void UpdateHostBaseline(BpfInteractiveObject obj)
        {
            if (obj == null)
            {
                return;
            }

            hostLastSamples[obj.ObjectId.ToString()] = new PoseSample
            {
                position = obj.transform.position,
                rotation = obj.transform.rotation,
            };
        }

        private void TickHostContinuousTransforms(float now, float ownerTimeout)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            ulong localId = manager.LocalClientId;
            List<BpfInteractiveObject> objects = BpfInteractiveRegistry.SnapshotObjects();
            for (int i = 0; i < objects.Count; i++)
            {
                BpfInteractiveObject obj = objects[i];
                if (obj == null)
                {
                    continue;
                }

                string key = obj.ObjectId.ToString();
                idByKey[key] = obj.ObjectId;
                if (!obj.isActiveAndEnabled)
                {
                    continue;
                }

                if (continuousTable.IsLocked(key))
                {
                    continue;
                }

                ulong owner = 0;
                bool claimed = authority.Claims.TryGetOwner(key, out owner);
                if (claimed && owner != localId)
                {
                    continue; // 远程占用期间由 Host 校验转发，不重复采样。
                }

                PoseSample current = new PoseSample
                {
                    position = obj.transform.position,
                    rotation = obj.transform.rotation,
                };
                PoseSample previous;
                if (!hostLastSamples.TryGetValue(key, out previous))
                {
                    hostLastSamples[key] = current;
                    hostMovingObjects[key] = false;
                    continue;
                }

                bool hostHeld = claimed && owner == localId;
                if (!previous.Near(current))
                {
                    hostLastSamples[key] = current;
                    uint seq = continuousTable.NextHostPose(key, sessionEpoch, localId, now,
                        hostHeld, out bool ignoredChanged);
                    BpfInteractivePosePayload payload = BuildPosePayload(obj, sessionEpoch, seq,
                        localId, hostHeld, (byte)(BpfInteractivePoseFlags.HostOrigin |
                            (hostHeld ? BpfInteractivePoseFlags.Held : BpfInteractivePoseFlags.None)));
                    BroadcastUnreliablePose(payload);
                    hostMovingObjects[key] = true;
                }
                else if (hostMovingObjects.TryGetValue(key, out bool moving) && moving)
                {
                    hostMovingObjects[key] = false;
                    BroadcastHostFinalPose(obj, hostHeld ? localId : 0, false);
                }
            }

            // 远程占用者持续未发送持有位姿时，Host 回收占用并广播最终状态。
            List<KeyValuePair<string, ulong>> claims =
                new List<KeyValuePair<string, ulong>>(authority.Claims.All);
            for (int i = 0; i < claims.Count; i++)
            {
                if (claims[i].Value == localId)
                {
                    continue;
                }

                if (continuousTable.TryExpireOwner(claims[i].Key, now, ownerTimeout, out ulong expired) &&
                    expired == claims[i].Value)
                {
                    BpfNetLog.Warning(LogTag, "claim_timeout",
                        "key=" + claims[i].Key + " owner=" + claims[i].Value);
                    ReleaseClaimInternal(claims[i].Key, claims[i].Value);
                }
            }
        }

        private BpfInteractivePosePayload BuildPosePayload(BpfInteractiveObject obj, int epoch,
            uint seq, ulong owner, bool held, byte flags)
        {
            obj.GetNetworkPose(out Vector3 localPos, out Quaternion localRot, out bool ignoredHeld,
                out ulong ignoredOwner, out uint ignoredSeq, out byte ignoredFlags);
            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            Vector3 sessionPos = transform.valid
                ? transform.ApplyToPosition(localPos)
                : localPos;
            Quaternion sessionRot = transform.valid
                ? transform.ApplyToRotation(localRot)
                : localRot;
            return new BpfInteractivePosePayload
            {
                id = obj.ObjectId,
                posX = sessionPos.x,
                posY = sessionPos.y,
                posZ = sessionPos.z,
                rotX = sessionRot.x,
                rotY = sessionRot.y,
                rotZ = sessionRot.z,
                rotW = sessionRot.w,
                ownerClientId = owner,
                held = held,
                epoch = epoch,
                seq = seq,
                flags = flags,
            };
        }

        private void BroadcastUnreliablePose(BpfInteractivePosePayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(160, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessageToAll(BpfNetMessage.InteractivePose, writer,
                        NetworkDelivery.Unreliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "pose_relay_failed", e.Message);
            }
        }

        private void BroadcastHostFinalPose(BpfInteractiveObject obj, ulong owner, bool locked)
        {
            if (obj == null)
            {
                return;
            }

            string key = obj.ObjectId.ToString();
            float now = Time.unscaledTime;
            uint seq;
            if (locked)
            {
                seq = continuousTable.MarkLocked(key, sessionEpoch);
            }
            else
            {
                seq = continuousTable.NextHostPose(key, sessionEpoch, owner, now, owner != 0,
                    out bool ignoredChanged);
            }

            byte flags = BpfInteractivePoseFlags.Final;
            if (locked)
            {
                flags |= BpfInteractivePoseFlags.Locked;
            }

            BpfInteractivePosePayload payload = BuildPosePayload(obj, sessionEpoch, seq, owner, false,
                flags);
            UpdateHostBaseline(obj);
            hostMovingObjects[key] = false;
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(160, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessageToAll(BpfNetMessage.InteractivePose, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "final_pose_send_failed", e.Message);
            }
        }

        public void BroadcastHostFinalPose(BpfObjectId id, bool locked)
        {
            BpfInteractiveObject obj = FindInteractiveObject(id);
            if (obj == null)
            {
                return;
            }

            BroadcastHostFinalPose(obj, 0, locked);
        }

        public void LockHostTransform(Transform target)
        {
            if (target == null)
            {
                return;
            }

            BpfInteractiveObject obj = target.GetComponent<BpfInteractiveObject>();
            if (obj == null)
            {
                obj = target.GetComponentInParent<BpfInteractiveObject>();
            }

            if (obj == null)
            {
                return;
            }

            string key = obj.ObjectId.ToString();
            ulong owner;
            if (authority.Claims.TryGetOwner(key, out owner))
            {
                ReleaseClaimInternal(key, owner);
            }

            BroadcastHostFinalPose(obj, 0, true);
        }

        public bool TryGrabHostLocal(BpfObjectId id)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return false;
            }

            string key = id.ToString();
            ulong owner;
            if (!authority.Claims.TryAcquire(key, manager.LocalClientId, out owner) ||
                owner != manager.LocalClientId)
            {
                return false;
            }

            BpfObjectState existing;
            int value = BpfObjectStateRegistry.TryGet(id, out existing) ? existing.value + 1 : 1;
            BpfObjectStateRegistry.Set(id, true, manager.LocalClientId, value);
            authority.BumpStateVersion();
            continuousTable.TrackClaimOwner(key, sessionEpoch, manager.LocalClientId,
                Time.unscaledTime);
            BpfInteractiveObject obj = FindInteractiveObject(id);
            if (obj != null)
            {
                obj.ApplyHostClaimState(true, manager.LocalClientId);
                UpdateHostBaseline(obj);
            }

            BroadcastInteractiveResult(id, true, true, manager.LocalClientId, false,
                authority.StateVersion, ++lastClaimSeq, ulong.MaxValue);
            BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
            return true;
        }

        public bool ReleaseHostLocal(BpfObjectId id)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return false;
            }

            string key = id.ToString();
            ulong owner;
            if (!authority.Claims.TryGetOwner(key, out owner) || owner != manager.LocalClientId)
            {
                return false;
            }

            BpfInteractiveObject obj = FindInteractiveObject(id);
            if (obj != null)
            {
                BroadcastHostFinalPose(obj, 0, false);
            }

            authority.Claims.Release(key, manager.LocalClientId);
            continuousTable.TrackClaimOwner(key, sessionEpoch, 0, Time.unscaledTime);
            BpfObjectState existing;
            int value = BpfObjectStateRegistry.TryGet(id, out existing) ? existing.value : 0;
            BpfObjectStateRegistry.Set(id, false, 0, value);
            if (obj != null)
            {
                obj.ApplyHostClaimState(false, 0);
            }

            authority.BumpStateVersion();
            BroadcastInteractiveResult(id, true, false, 0, false, authority.StateVersion,
                ++lastClaimSeq, ulong.MaxValue);
            BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
            return true;
        }

        public void HandleHostInteractiveRequest(ulong senderClientId,
            BpfInteractiveRequestPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            bool playing = boot != null && boot.SessionPhase == BpfSessionPhase.Playing;
            EnsureHostContextCaptured();
            BpfRequestEnvelope request = new BpfRequestEnvelope
            {
                SenderClientId = senderClientId,
                ReportedClientId = payload.clientId,
                RequestSeq = payload.requestSeq,
                ExpectedStateVersion = payload.expectedStateVersion,
                Operation = payload.grab ? BpfOperationKind.Grab : BpfOperationKind.Release,
                ActionKey = payload.actionKey.ToString(),
                NodeName = BpfStepAuthority.ActiveNodeName(),
                TopicName = BpfStepAuthority.ActiveTopicName(),
                StepIndex = BpfStepAuthority.ActiveStepIndex(),
                ObjectId = payload.id,
            };

            BpfRequestOutcome outcome = authority.EvaluateAndExecute(request, playing, envelope =>
            {
                string key = payload.id.ToString();
                if (payload.grab)
                {
                    ulong owner;
                    if (!authority.Claims.TryAcquire(key, envelope.SenderClientId, out owner))
                    {
                        return new BpfAuthorityExecutionResult
                        {
                            Accepted = false,
                            StateChanged = false,
                            Reason = "occupied",
                        };
                    }

                    return new BpfAuthorityExecutionResult
                    {
                        Accepted = true,
                        StateChanged = true,
                        Reason = "granted",
                    };
                }

                ulong currentOwner;
                if (authority.Claims.TryGetOwner(key, out currentOwner) &&
                    currentOwner != envelope.SenderClientId)
                {
                    return new BpfAuthorityExecutionResult
                    {
                        Accepted = false,
                        StateChanged = false,
                        Reason = "not_owner",
                    };
                }

                if (payload.poseSeq > 0)
                {
                    BpfInteractiveObject target = FindInteractiveObject(payload.id);
                    if (target != null)
                    {
                        Vector3 sessionPos = new Vector3(payload.finalPosX, payload.finalPosY,
                            payload.finalPosZ);
                        Quaternion sessionRot = new Quaternion(payload.finalRotX, payload.finalRotY,
                            payload.finalRotZ, payload.finalRotW).normalized;
                        target.ApplyHostStreamPose(SessionToLocalPosition(sessionPos),
                            SessionToLocalRotation(sessionRot));
                    }
                }

                bool released = authority.Claims.Release(key, envelope.SenderClientId);
                return new BpfAuthorityExecutionResult
                {
                    Accepted = true,
                    StateChanged = released,
                    Reason = "released",
                };
            });

            if (!outcome.Accepted)
            {
                BpfInteractiveResultPayload reject = new BpfInteractiveResultPayload
                {
                    id = payload.id,
                    granted = false,
                    held = false,
                    ownerClientId = 0,
                    epoch = sessionEpoch,
                    stateVersion = outcome.StateVersion,
                    claimSeq = ++lastClaimSeq,
                    locked = false,
                };
                SendInteractiveResult(senderClientId, reject);
                BpfNetLog.Warning(LogTag, "interactive_rejected",
                    "client=" + senderClientId + " id=" + payload.id + " reason=" + outcome.Reason);
                return;
            }

            if (outcome.IsDuplicate)
            {
                return;
            }

            string objectKey = payload.id.ToString();
            BpfInteractiveObject obj = FindInteractiveObject(payload.id);
            BpfObjectState existing;
            int value = BpfObjectStateRegistry.TryGet(payload.id, out existing)
                ? existing.value
                : 0;
            if (payload.grab)
            {
                BpfObjectStateRegistry.Set(payload.id, true, senderClientId, value + 1);
                continuousTable.TrackClaimOwner(objectKey, sessionEpoch, senderClientId,
                    Time.unscaledTime);
                if (obj != null)
                {
                    obj.ApplyHostClaimState(true, senderClientId);
                    obj.ApplyHostStreamPose(obj.transform.position, obj.transform.rotation);
                    UpdateHostBaseline(obj);
                }

                BroadcastInteractiveResult(payload.id, true, true, senderClientId, false,
                    outcome.StateVersion, ++lastClaimSeq, ulong.MaxValue);
            }
            else
            {
                if (obj != null)
                {
                    BroadcastHostFinalPose(obj, 0, false);
                }

                continuousTable.TrackClaimOwner(objectKey, sessionEpoch, 0, Time.unscaledTime);
                BpfObjectStateRegistry.Set(payload.id, false, 0, value);
                if (obj != null)
                {
                    obj.ApplyHostClaimState(false, 0);
                }

                BroadcastInteractiveResult(payload.id, true, false, 0, false,
                    outcome.StateVersion, ++lastClaimSeq, ulong.MaxValue);
            }

            if (outcome.StateChanged)
            {
                PublishHostStateAfterExecution();
            }
        }

        private void BroadcastInteractiveResult(BpfObjectId id, bool granted, bool held,
            ulong ownerClientId, bool locked, int stateVersion, uint claimSeq, ulong targetClientId)
        {
            BpfInteractiveResultPayload payload = new BpfInteractiveResultPayload
            {
                id = id,
                granted = granted,
                held = held,
                ownerClientId = ownerClientId,
                epoch = sessionEpoch,
                stateVersion = stateVersion,
                claimSeq = claimSeq,
                locked = locked,
            };
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    if (targetClientId == ulong.MaxValue)
                    {
                        messaging.SendNamedMessageToAll(BpfNetMessage.InteractiveResult, writer,
                            BpfNetSend.ReliableState);
                    }
                    else
                    {
                        messaging.SendNamedMessage(BpfNetMessage.InteractiveResult, targetClientId,
                            writer, BpfNetSend.ReliableState);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "interactive_result_send_failed", e.Message);
            }
        }

        private void SendInteractiveResult(ulong clientId, BpfInteractiveResultPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessage(BpfNetMessage.InteractiveResult, clientId, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "interactive_result_send_failed", e.Message);
            }
        }

        private void ReleaseClaimInternal(string key, ulong owner)
        {
            ulong current;
            if (!authority.Claims.TryGetOwner(key, out current) || current != owner)
            {
                return;
            }

            BpfInteractiveObject obj = FindInteractiveObjectByKey(key);
            BpfObjectId id = obj != null ? obj.ObjectId : default;

            authority.Claims.Release(key, owner);
            continuousTable.TrackClaimOwner(key, sessionEpoch, 0, Time.unscaledTime);
            if (obj != null)
            {
                BroadcastHostFinalPose(obj, 0, false);
                BpfObjectState existing;
                int value = BpfObjectStateRegistry.TryGet(id, out existing) ? existing.value : 0;
                BpfObjectStateRegistry.Set(id, false, 0, value);
                obj.ApplyHostClaimState(false, 0);
            }

            authority.BumpStateVersion();
            if (obj != null)
            {
                BroadcastInteractiveResult(id, false, false, 0, false,
                    authority.StateVersion, ++lastClaimSeq, ulong.MaxValue);
            }

            BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
        }

        public void ReleaseClientOwnership(ulong clientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            List<BpfObjectState> states = BpfObjectStateRegistry.Snapshot();
            List<BpfObjectId> owned = new List<BpfObjectId>();
            for (int i = 0; i < states.Count; i++)
            {
                if (states[i].used && states[i].ownerClientId == clientId)
                {
                    owned.Add(states[i].id);
                }
            }

            hostSyncTracker.OnDisconnected(clientId);
            authority.OnClientDisconnected(clientId);
            bool releasedAny = owned.Count > 0;
            if (releasedAny)
            {
                authority.BumpStateVersion();
            }

            for (int i = 0; i < owned.Count; i++)
            {
                BpfObjectId id = owned[i];
                BpfInteractiveObject obj = FindInteractiveObject(id);
                if (obj != null)
                {
                    BroadcastHostFinalPose(obj, 0, false);
                    obj.ApplyHostClaimState(false, 0);
                }

                string key = id.ToString();
                continuousTable.TrackClaimOwner(key, sessionEpoch, 0, Time.unscaledTime);
                BpfObjectState existing;
                int value = BpfObjectStateRegistry.TryGet(id, out existing) ? existing.value : 0;
                BpfObjectStateRegistry.Set(id, false, 0, value);
                BroadcastInteractiveResult(id, false, false, 0, false, authority.StateVersion,
                    ++lastClaimSeq, ulong.MaxValue);
            }

            if (releasedAny)
            {
                BroadcastStateCommit(false, string.Empty, ulong.MaxValue);
            }
        }

        public void HandleInteractiveResultPayload(BpfInteractiveResultPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || manager.IsServer)
            {
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                RunOrDefer(() => HandleInteractiveResultPayload(payload));
                return;
            }

            if (!LatchHostEpoch(payload.epoch) ||
                (payload.epoch != 0 && payload.epoch != sessionEpoch))
            {
                return;
            }

            if (payload.stateVersion > 0 && payload.stateVersion < appliedStateVersion)
            {
                return;
            }

            string key = payload.id.ToString();
            bool effectiveHeld = payload.granted && payload.held && payload.ownerClientId != 0;
            localClaims.SetOwner(key, effectiveHeld ? payload.ownerClientId : 0);
            BpfObjectState existing;
            int value = BpfObjectStateRegistry.TryGet(payload.id, out existing) ? existing.value : 0;
            BpfObjectStateRegistry.Set(payload.id, effectiveHeld, effectiveHeld
                ? payload.ownerClientId
                : 0, value);
            if (payload.locked)
            {
                continuousTable.SeedFromSnapshot(key, payload.epoch, 0, true);
            }

            BpfInteractiveRegistry.ApplyResult(payload);
        }

        public void HandleInteractivePoseMessage(ulong senderClientId,
            BpfInteractivePosePayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null)
            {
                return;
            }

            float now = Time.unscaledTime;
            string key = payload.id.ToString();
            if (manager.IsServer)
            {
                if (senderClientId == manager.LocalClientId)
                {
                    return;
                }

                if (payload.epoch != sessionEpoch)
                {
                    return;
                }

                ulong owner;
                if (!authority.Claims.TryGetOwner(key, out owner) || owner != senderClientId)
                {
                    return;
                }

                uint authoritySeq;
                if (!continuousTable.TryAcceptOwnerCandidate(key, senderClientId, owner, payload.seq,
                    payload.epoch, now, out authoritySeq))
                {
                    return;
                }

                BpfInteractiveObject target = FindInteractiveObject(payload.id);
                if (target != null)
                {
                    Vector3 sessionPos = new Vector3(payload.posX, payload.posY, payload.posZ);
                    Quaternion sessionRot = new Quaternion(payload.rotX, payload.rotY, payload.rotZ,
                        payload.rotW).normalized;
                    target.ApplyHostStreamPose(SessionToLocalPosition(sessionPos),
                        SessionToLocalRotation(sessionRot));
                    hostLastSamples[key] = new PoseSample
                    {
                        position = target.transform.position,
                        rotation = target.transform.rotation,
                    };
                }

                BpfInteractivePosePayload relay = payload;
                relay.epoch = sessionEpoch;
                relay.seq = authoritySeq;
                relay.ownerClientId = senderClientId;
                relay.held = true;
                relay.flags = BpfInteractivePoseFlags.Held;
                BroadcastUnreliablePose(relay);
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                return;
            }

            if (!LatchHostEpoch(payload.epoch) || payload.epoch != sessionEpoch)
            {
                return;
            }

            if (payload.ownerClientId == manager.LocalClientId &&
                (payload.flags & BpfInteractivePoseFlags.HostOrigin) == 0 &&
                (payload.flags & BpfInteractivePoseFlags.Final) == 0)
            {
                return;
            }

            bool isFinal = (payload.flags & BpfInteractivePoseFlags.Final) != 0;
            bool isLocked = (payload.flags & BpfInteractivePoseFlags.Locked) != 0;
            bool hardAlign;
            if (!continuousTable.TryAcceptRemotePose(key, payload.epoch, payload.seq, isFinal,
                isLocked, out hardAlign))
            {
                return;
            }

            BpfInteractiveRegistry.ApplyRemotePose(payload, hardAlign || isFinal || isLocked);
        }

        // ------------------------------------------------------------ 绘制预览

        public bool PublishDrawPreview(BpfObjectId handleId, Vector3 worldStart, Vector3 worldEnd,
            bool active)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsListening)
            {
                return false;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return false;
            }

            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            Vector3 start = transform.valid ? transform.ApplyToPosition(worldStart) : worldStart;
            Vector3 end = transform.valid ? transform.ApplyToPosition(worldEnd) : worldEnd;
            Dictionary<string, string> json = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "sx", start.x.ToString("F5", CultureInfo.InvariantCulture) },
                { "sy", start.y.ToString("F5", CultureInfo.InvariantCulture) },
                { "sz", start.z.ToString("F5", CultureInfo.InvariantCulture) },
                { "ex", end.x.ToString("F5", CultureInfo.InvariantCulture) },
                { "ey", end.y.ToString("F5", CultureInfo.InvariantCulture) },
                { "ez", end.z.ToString("F5", CultureInfo.InvariantCulture) },
            };
            nextPreviewSeq++;
            BpfContinuousPreviewPayload payload = new BpfContinuousPreviewPayload
            {
                epoch = manager.IsServer ? sessionEpoch : (sessionEpoch == 0 ? 0 : sessionEpoch),
                seq = nextPreviewSeq,
                channel = BpfCollabText.To64("M05.MoDou"),
                handleId = handleId,
                active = active,
                stateJson = BpfCollabText.To512(BpfCollabJson.Serialize(json)),
            };
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(768, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    if (manager.IsServer)
                    {
                        BroadcastPreparedPreview(payload);
                    }
                    else
                    {
                        BpfNetSend.ToHostOrAll(manager, BpfNetMessage.ContinuousPreview, writer,
                            NetworkDelivery.Unreliable);
                    }
                }

                return true;
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "preview_send_failed", e.Message);
                return false;
            }
        }

        private void BroadcastPreparedPreview(BpfContinuousPreviewPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || !manager.IsServer || messaging == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(768, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessageToAll(BpfNetMessage.ContinuousPreview, writer,
                        NetworkDelivery.Unreliable);
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "preview_send_failed", e.Message);
            }
        }

        public void HandleContinuousPreviewPayload(ulong senderClientId,
            BpfContinuousPreviewPayload payload)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null)
            {
                return;
            }

            string channel = payload.channel.ToString();
            if (channel != "M05.MoDou")
            {
                return;
            }

            if (manager.IsServer)
            {
                if (senderClientId == manager.LocalClientId)
                {
                    return;
                }

                if (payload.epoch != sessionEpoch || !string.Equals(
                    BpfStepAuthority.ActiveNodeName(), BpfCollaborationScope.M05,
                    StringComparison.Ordinal))
                {
                    return;
                }

                if (payload.active)
                {
                    string handleKey = payload.handleId.ToString();
                    ulong owner;
                    if (!authority.Claims.TryGetOwner(handleKey, out owner) ||
                        owner != senderClientId)
                    {
                        return;
                    }
                }

                previewOwnerChannel = channel;
                previewOwnerClientId = senderClientId;
                BpfContinuousPreviewPayload relay = payload;
                relay.epoch = sessionEpoch;
                relay.seq = ++nextPreviewSeq;
                lastRemotePreview = relay;
                hasRemotePreview = relay.active;
                lastRemotePreviewReceiveTime = Time.unscaledTime;
                BroadcastPreparedPreview(relay);
                return;
            }

            if (!clientSnapshotReady || IsClientSnapshotStaging)
            {
                return;
            }

            if (!LatchHostEpoch(payload.epoch) || payload.epoch != sessionEpoch)
            {
                return;
            }

            bool ignoredHard;
            if (!continuousTable.TryAcceptRemotePose("preview:" + channel, payload.epoch,
                payload.seq, true, false, out ignoredHard))
            {
                return;
            }

            lastRemotePreview = payload;
            hasRemotePreview = payload.active;
            lastRemotePreviewReceiveTime = Time.unscaledTime;
        }

        public bool TryGetRemoteDrawPreview(out Vector3 startSession, out Vector3 endSession,
            out float ageSeconds)
        {
            startSession = Vector3.zero;
            endSession = Vector3.zero;
            ageSeconds = 0f;
            if (!hasRemotePreview || lastRemotePreview.epoch != sessionEpoch)
            {
                return false;
            }

            string json = lastRemotePreview.stateJson.ToString();
            float sx, sy, sz, ex, ey, ez;
            if (!TryParseFloat(json, "sx", out sx) || !TryParseFloat(json, "sy", out sy) ||
                !TryParseFloat(json, "sz", out sz) || !TryParseFloat(json, "ex", out ex) ||
                !TryParseFloat(json, "ey", out ey) || !TryParseFloat(json, "ez", out ez))
            {
                return false;
            }

            startSession = new Vector3(sx, sy, sz);
            endSession = new Vector3(ex, ey, ez);
            ageSeconds = Time.unscaledTime - lastRemotePreviewReceiveTime;
            return true;
        }

        private static bool TryParseFloat(string json, string key, out float value)
        {
            string text = BpfCollabJson.Get(json, key, string.Empty);
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private float lastRemotePreviewReceiveTime;

        public bool ShouldDropStaleAuthoritative(int epoch, int version)
        {
            if (epoch != 0 && sessionEpoch != 0 && epoch != sessionEpoch)
            {
                return true;
            }

            if (clientSnapshotReady && version > 0 && version < appliedStateVersion)
            {
                return true;
            }

            if (snapshotBuffer.IsStaging && version > 0 && version <= snapshotBuffer.StateVersion)
            {
                return true;
            }

            return false;
        }

        public void DeferWhileStaging(Action action)
        {
            if (action == null)
            {
                return;
            }

            if (clientSnapshotReady && !IsClientSnapshotStaging)
            {
                action();
                return;
            }

            RunOrDefer(action);
        }

        public void NotifyLocalSceneReady(Scene scene)
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.NetworkManager == null || !boot.NetworkManager.IsListening ||
                boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            if (boot.NetworkManager.IsServer)
            {
                EnsureHostContextCaptured();
                SyncHostStateIfNeeded();
                return;
            }

            ClearSnapshotStage();
            hasPendingCommit = false;
            hasRemoteTopicState = false;
            remoteTopicPendingApply = false;
            clientSnapshotReady = false;
            clientSyncHealthy = false;
            snapshotRequestCount = 0;
            lastSnapshotRequestReason = BpfSnapshotRequestReason.SceneReady;
            nextSnapshotRequestTime = 0f;
        }

        // ------------------------------------------------------------ 业务结果

        public void HandleBusinessResultPayload(BpfBusinessResultPayload payload)
        {
            lastBusinessResult = payload;
            hasBusinessResult = true;
            string reason = payload.reason.ToString();
            LastClientOutcome = new BpfRequestOutcome
            {
                Accepted = payload.accepted,
                StateVersion = payload.stateVersion,
                Reason = reason,
                AuthoritativeState = payload.authoritativeState.ToString(),
            };

            if (!payload.accepted && !string.IsNullOrEmpty(reason))
            {
                BpfNetLog.Warning(LogTag, "business_rejected",
                    "Host 拒绝请求 #" + payload.requestSeq + "：" + reason);
            }

            BusinessResultReceived?.Invoke(payload);
        }

        // ------------------------------------------------------------ Client 请求发送

        public uint NextClientRequestSeq()
        {
            clientRequestSeq++;
            if (clientRequestSeq == 0)
            {
                clientRequestSeq = 1;
            }

            lastClientRequestSeq = clientRequestSeq;
            return clientRequestSeq;
        }

        public bool SendClientRequest(BpfOperationKind operation, string actionKey,
            BpfObjectId id, string inputData, string specialState, string targetPath,
            string nodeOverride = null, string topicOverride = null, int stepOverride = -1,
            int expectedStateVersionOverride = -1)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (manager == null || manager.IsServer || messaging == null)
            {
                return false;
            }

            if (!clientSnapshotReady || !clientSyncHealthy)
            {
                return false;
            }

            string nodeName = nodeOverride ?? BpfStepAuthority.ActiveNodeName();
            string topicName = topicOverride ?? BpfStepAuthority.ActiveTopicName();
            int stepIndex = stepOverride >= 0 ? stepOverride : BpfStepAuthority.ActiveStepIndex();
            int expected = expectedStateVersionOverride >= 0
                ? expectedStateVersionOverride
                : appliedStateVersion;

            BpfInteractionRequestPayload payload = new BpfInteractionRequestPayload
            {
                clientId = manager.LocalClientId,
                id = id,
                nodeName = BpfCollabText.To64(nodeName),
                topicName = BpfCollabText.To64(topicName),
                stepIndex = stepIndex,
                targetPath = BpfCollabText.To512(targetPath ?? string.Empty),
                requestSeq = NextClientRequestSeq(),
                expectedStateVersion = expected,
                operation = (byte)operation,
                actionKey = BpfCollabText.To64(actionKey ?? string.Empty),
                inputData = BpfCollabText.To512(inputData ?? string.Empty),
                specialState = BpfCollabText.To2048(specialState ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.InteractionRequest, writer,
                        BpfNetSend.ReliableState);
                }

                return true;
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "client_request_failed", e.Message);
                return false;
            }
        }

        // ------------------------------------------------------------ 消息入口

        public static void HandleTopicStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfTopicStatePayload payload);
            if (Instance != null)
            {
                Instance.HandleTopicStatePayload(payload);
            }
        }

        public static void HandleCollaborationStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfCollaborationStatePayload payload);
            if (Instance != null)
            {
                Instance.HandleCollaborationStatePayload(payload);
            }
        }

        public static void HandleStateCommitMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfStateCommitPayload payload);
            if (Instance != null)
            {
                Instance.HandleStateCommitPayload(payload);
            }
        }

        public static void HandleStateAckMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfStateAckPayload payload);
            if (Instance != null)
            {
                Instance.HandleHostStateAck(senderClientId, payload);
            }
        }

        public static void HandleSyncHeartbeatMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfSyncHeartbeatPayload payload);
            if (Instance != null)
            {
                Instance.HandleSyncHeartbeatPayload(payload);
            }
        }

        public static void HandleSnapshotManifestMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfSnapshotManifestPayload payload);
            if (Instance != null)
            {
                Instance.HandleSnapshotManifestPayload(payload);
            }
        }

        public static void HandleSessionSnapshotRequestMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfSnapshotRequestPayload payload);
            if (Instance != null)
            {
                Instance.HandleClientSnapshotRequestPayload(senderClientId, payload);
            }
        }

        public static void HandleContinuousPreviewMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfContinuousPreviewPayload payload);
            if (Instance != null)
            {
                Instance.HandleContinuousPreviewPayload(senderClientId, payload);
            }
        }

        public static void HandleObjectSnapshotMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out int count);
            reader.ReadValueSafe(out int epoch);
            reader.ReadValueSafe(out FixedString64Bytes snapshotId);
            reader.ReadValueSafe(out int version);
            reader.ReadValueSafe(out int partIndex);
            reader.ReadValueSafe(out int partCount);
            List<BpfObjectState> items = new List<BpfObjectState>(Mathf.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                reader.ReadNetworkSerializable(out BpfObjectState state);
                items.Add(state);
            }

            if (Instance != null)
            {
                Instance.HandleObjectSnapshotSection(epoch, snapshotId.ToString(), version,
                    partIndex, partCount, items);
            }
        }

        public static void HandleBusinessResultMessage(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfBusinessResultPayload payload);
            if (Instance != null)
            {
                Instance.HandleBusinessResultPayload(payload);
            }
        }
    }
}
