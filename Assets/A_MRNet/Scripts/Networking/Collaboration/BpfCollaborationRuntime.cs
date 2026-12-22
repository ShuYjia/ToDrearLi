using System;
using System.Collections.Generic;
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
        private const string LogTag = "Bpf|Collab";
        private const float HeartbeatInterval = 2f;
        private const float SnapshotRetryInterval = 1.5f;

        private sealed class LiveChunkMeta
        {
            public string nodeName;
            public string moduleKey;
            public int stateVersion;
        }

        public static BpfCollaborationRuntime Instance { get; private set; }

        private readonly BpfCollaborationAuthority authority = new BpfCollaborationAuthority();
        private readonly BpfSnapshotAssembler snapshotAssembler = new BpfSnapshotAssembler();
        private readonly BpfSnapshotAssembler liveAssembler = new BpfSnapshotAssembler();
        private readonly Dictionary<string, LiveChunkMeta> liveChunkMeta =
            new Dictionary<string, LiveChunkMeta>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> appliedModuleVersions =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> lastModuleStates =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private bool sessionActive;
        private float nextHeartbeatTime;

        // ---- Host ----
        private int stateEpoch;
        private uint snapshotSeq;
        private int lastBroadcastModuleCount = -1;

        // ---- Client ----
        private bool hasRemoteTopicState;
        private BpfTopicStatePayload remoteTopicState;
        private bool remoteTopicPendingApply;
        private int appliedStateVersion;
        private bool clientSnapshotReady;
        private bool snapshotTopicPending;
        private BpfTopicStatePayload pendingSnapshotTopic;
        private bool snapshotMapPending;
        private int snapshotMapVersion;
        private Dictionary<string, string> completedSnapshotMap;
        private float nextSnapshotRequestTime;
        private float nextSnapshotApplyTime;
        private int snapshotRequestCount;
        private uint clientRequestSeq;
        private uint lastClientRequestSeq;
        private float remoteSwitchWarnTime;

        // ---- BusinessResult ----
        private BpfBusinessResultPayload lastBusinessResult;
        private bool hasBusinessResult;

        public BpfCollaborationAuthority Authority => authority;
        public int StateVersion => authority.StateVersion;
        public int AppliedStateVersion => appliedStateVersion;
        public bool ClientSnapshotReady => clientSnapshotReady;
        public uint ClientRequestSeq => clientRequestSeq;
        public BpfBusinessResultPayload LastBusinessResult => lastBusinessResult;
        public bool HasBusinessResult => hasBusinessResult;
        public BpfRequestOutcome LastClientOutcome { get; private set; }

        public event Action<BpfBusinessResultPayload> BusinessResultReceived;

        private void Awake()
        {
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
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
            if (boot.NetworkManager.IsHost)
            {
                EnsureHostContextCaptured();
                SyncHostStateIfNeeded();
                HeartbeatTopicStateIfNeeded();
            }
            else
            {
                TickClientSnapshotRequest(boot);
                ApplyPendingRemoteTopic();
                TryApplyCompletedSnapshot();
            }
        }

        // ------------------------------------------------------------ 会话重置

        public void ResetSessionState()
        {
            authority.ResetSession();
            appliedModuleVersions.Clear();
            lastModuleStates.Clear();
            snapshotAssembler.Reset();
            liveAssembler.Reset();
            liveChunkMeta.Clear();
            hasRemoteTopicState = false;
            remoteTopicState = default;
            remoteTopicPendingApply = false;
            appliedStateVersion = 0;
            clientSnapshotReady = false;
            snapshotTopicPending = false;
            pendingSnapshotTopic = default;
            snapshotMapPending = false;
            completedSnapshotMap = null;
            snapshotRequestCount = 0;
            nextSnapshotRequestTime = 0f;
            nextSnapshotApplyTime = 0f;
            clientRequestSeq = 0;
            lastClientRequestSeq = 0;
            stateEpoch = 0;
            snapshotSeq = 0;
            lastBroadcastModuleCount = -1;
            sessionActive = false;
            hasBusinessResult = false;
            BpfStepAuthority.SetRemoteApplying(false);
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

                if (hasExisting &&
                    string.Equals(existing.stateJson ?? string.Empty, state, StringComparison.Ordinal))
                {
                    continue;
                }

                changedModuleKeys.Add(module.ModuleKey);
                changedModules.Add(new BpfModuleStateRecord
                {
                    nodeName = module.NodeName ?? string.Empty,
                    moduleKey = module.ModuleKey,
                    stateJson = state,
                });
            }

            if (!topicChanged && changedModules.Count == 0)
            {
                return false;
            }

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
                BroadcastModuleState(record.nodeName, record.moduleKey,
                    string.IsNullOrEmpty(record.stateJson) ? "{}" : record.stateJson);
            }

            BpfNetLog.Info(LogTag, "state_synced",
                "Host 权威版本 v" + authority.StateVersion
                + " topic=" + (topicChanged ? "changed" : "same")
                + " modules=" + changedModules.Count);
            return true;
        }

        private void HeartbeatTopicStateIfNeeded()
        {
            if (Time.time < nextHeartbeatTime)
            {
                return;
            }

            nextHeartbeatTime = Time.time + HeartbeatInterval;
            if (authority.TopicSnapshot.HasContext)
            {
                BroadcastTopicState(false);
            }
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

                if (hasExisting &&
                    string.Equals(existing.stateJson ?? string.Empty, state, StringComparison.Ordinal))
                {
                    continue;
                }

                authority.SyncModuleState(module.NodeName, module.ModuleKey, state, false);
                changed.Add(new BpfModuleStateRecord
                {
                    nodeName = module.NodeName,
                    moduleKey = module.ModuleKey,
                    stateJson = state,
                });
            }

            BroadcastTopicState(false);
            for (int i = 0; i < changed.Count; i++)
            {
                BroadcastModuleState(changed[i].nodeName, changed[i].moduleKey,
                    string.IsNullOrEmpty(changed[i].stateJson) ? "{}" : changed[i].stateJson);
            }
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
                using (FastBufferWriter writer = new FastBufferWriter(4500, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessage(BpfNetMessage.BusinessResult, request.SenderClientId,
                        writer, NetworkDelivery.Reliable);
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
                            BpfNetMessage.TopicState, writer, NetworkDelivery.Reliable);
                    }
                    else
                    {
                        messaging.SendNamedMessage(BpfNetMessage.TopicState, targetClientId,
                            writer, NetworkDelivery.Reliable);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "topic_broadcast_failed", e.Message);
            }
        }

        private BpfTopicStatePayload BuildTopicStatePayload(BpfTopicSnapshot snapshot, bool isSnapshot)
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
            };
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

            string state = stateJson ?? string.Empty;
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
                    };

                    using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                    {
                        writer.WriteNetworkSerializable(payload);
                        messaging.SendNamedMessageToAll(
                            BpfNetMessage.CollaborationState, writer, NetworkDelivery.Reliable);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "module_broadcast_failed", e.Message);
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

            // 固定顺序：TopicState(snapshot) → CollaborationState 分片 → 货架/对象/抓取物（由调用方继续）。
            BroadcastTopicState(true, clientId);
            SendCollabSnapshotMapToClient(clientId);
        }

        private void SendCollabSnapshotMapToClient(ulong clientId)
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
            List<BpfModuleStateRecord> records = authority.SnapshotModuleStates();
            for (int i = 0; i < records.Count; i++)
            {
                BpfModuleStateRecord record = records[i];
                if (string.IsNullOrEmpty(record.moduleKey))
                {
                    continue;
                }

                map[BpfCollaborationAuthority.ModuleStateKey(record.nodeName, record.moduleKey)] =
                    record.stateJson ?? string.Empty;
            }

            string serializedMap = BpfCollabJson.Serialize(map);
            List<string> chunks = BpfSnapshotChunker.Split(serializedMap);
            string snapshotId = "snap-" + authority.StateVersion + "-" + (++snapshotSeq);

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
                        nodeName = BpfCollabText.To64(authority.ActiveNodeName),
                        moduleKey = BpfCollabText.To64("__snapshot__"),
                        stateJson = BpfCollabText.To4096(chunks[i]),
                        isSnapshotPart = true,
                    };

                    using (FastBufferWriter writer = new FastBufferWriter(8192, Allocator.Temp))
                    {
                        writer.WriteNetworkSerializable(payload);
                        messaging.SendNamedMessage(BpfNetMessage.CollaborationState, clientId,
                            writer, NetworkDelivery.Reliable);
                    }
                }
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "collab_snapshot_failed", e.Message);
            }
        }

        /// <summary>Host 收到 Client 的完整快照请求。</summary>
        public void HandleClientSnapshotRequest(ulong senderClientId, int lastAppliedVersion, bool isReconnect)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            authority.OnClientReconnected(senderClientId);
            BpfNetLog.Info(LogTag, "snapshot_request",
                "client=" + senderClientId + " lastApplied=" + lastAppliedVersion
                + " reconnect=" + isReconnect);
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

            if (Time.time < nextSnapshotRequestTime)
            {
                return;
            }

            nextSnapshotRequestTime = Time.time + SnapshotRetryInterval;
            NetworkManager manager = boot.NetworkManager;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            snapshotRequestCount++;
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(32, Allocator.Temp))
                {
                    writer.WriteValueSafe(manager.LocalClientId);
                    writer.WriteValueSafe(appliedStateVersion);
                    writer.WriteValueSafe(snapshotRequestCount > 1);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.SessionSnapshotRequest, writer,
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

        // ------------------------------------------------------------ Client 状态接收

        public void HandleTopicStatePayload(BpfTopicStatePayload payload)
        {
            if (payload.isSnapshot)
            {
                pendingSnapshotTopic = payload;
                snapshotTopicPending = true;
                TryApplyCompletedSnapshot();
                return;
            }

            if (payload.stateVersion > 0 && payload.stateVersion < appliedStateVersion)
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
                string snapshotId;
                string ignoredModule;
                string stateJson;
                if (!snapshotAssembler.Collect(payload, out snapshotId, out ignoredModule, out stateJson))
                {
                    return; // 未收齐不应用半套状态。
                }

                snapshotMapVersion = payload.stateVersion;
                completedSnapshotMap = BpfCollabJson.Parse(stateJson);
                snapshotMapPending = true;
                TryApplyCompletedSnapshot();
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
                ApplyRemoteModuleState(meta.nodeName, meta.moduleKey, stateJson, meta.stateVersion, false);
                return;
            }

            ApplyRemoteModuleState(payload.nodeName.ToString(), payload.moduleKey.ToString(),
                payload.stateJson.ToString(), payload.stateVersion, false);
        }

        private void TryApplyCompletedSnapshot()
        {
            if (!snapshotTopicPending || !snapshotMapPending || completedSnapshotMap == null)
            {
                return;
            }

            if (snapshotMapVersion != pendingSnapshotTopic.stateVersion)
            {
                return;
            }

            // 题目/节点尚未就绪（例如场景面板仍在加载）时限流重试；
            // 保留全部待应用数据，绝不丢弃快照只应用一半。
            if (Time.unscaledTime < nextSnapshotApplyTime)
            {
                return;
            }

            BpfTopicStatePayload topic = pendingSnapshotTopic;
            if (!TryApplyRemoteTopicPayload(topic, false))
            {
                nextSnapshotApplyTime = Time.unscaledTime + 0.1f;
                return;
            }

            Dictionary<string, string> map = completedSnapshotMap;
            snapshotTopicPending = false;
            snapshotMapPending = false;
            completedSnapshotMap = null;

            lastModuleStates.Clear();
            foreach (KeyValuePair<string, string> pair in map)
            {
                string key = pair.Key;
                int separator = key.IndexOf('|');
                if (separator <= 0)
                {
                    continue;
                }

                string nodeName = key.Substring(0, separator);
                string moduleKey = key.Substring(separator + 1);
                lastModuleStates[key] = pair.Value ?? string.Empty;
                ApplyRemoteModuleState(nodeName, moduleKey, pair.Value, topic.stateVersion, true);
            }

            clientSnapshotReady = true;
            BpfNetLog.Info(LogTag, "snapshot_applied",
                "已应用完整协作快照 v" + topic.stateVersion + " modules=" + map.Count);
        }

        private void ApplyPendingRemoteTopic()
        {
            if (!hasRemoteTopicState || !remoteTopicPendingApply)
            {
                return;
            }

            if (TryApplyRemoteTopicPayload(remoteTopicState, true))
            {
                hasRemoteTopicState = false;
                remoteTopicPendingApply = false;
            }
        }

        private bool TryApplyRemoteTopicPayload(BpfTopicStatePayload payload, bool reapplyCachedModules)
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

            appliedStateVersion = Mathf.Max(appliedStateVersion, payload.stateVersion);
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
                        appliedStateVersion, true);
                }
            }

            // 客户端仅在完整快照（题目 + 全部模块状态）原子应用后才允许发起请求。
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
            lastModuleStates[key] = stateJson ?? string.Empty;
            int appliedVersion = 0;
            bool hasAppliedVersion = appliedModuleVersions.TryGetValue(key, out appliedVersion);
            if (!force && hasAppliedVersion && stateVersion < appliedVersion)
            {
                return false;
            }

            // 同版本重复广播仍应用，保证幂等校正（视觉/输入值可能曾丢失）。

            bool previous = BpfStepAuthority.IsRemoteApplying;
            BpfStepAuthority.SetRemoteApplying(true);
            try
            {
                module.ApplyRemoteState(stateJson ?? string.Empty, stateVersion);
                appliedModuleVersions[key] = Mathf.Max(stateVersion, appliedVersion);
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
                        NetworkDelivery.Reliable);
                }

                return true;
            }
            catch (Exception e)
            {
                BpfNetLog.Warning(LogTag, "client_request_failed", e.Message);
                return false;
            }
        }
    }
}
