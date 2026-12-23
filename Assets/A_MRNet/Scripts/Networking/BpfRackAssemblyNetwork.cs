using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 货架装配动态物体（背包召唤出的部件/工具）的联机协调器。
    ///
    /// 权威模型：
    ///   - Host 是唯一权威：Client 只发召唤/放置请求，Host 校验后执行原生成逻辑并广播；
    ///   - 每个 Host 生成的实例带一个会话内唯一的 <c>runtimeInstanceId</c>（从 1 递增），
    ///     该值进入 <see cref="BpfObjectId"/> 的相等/哈希/序列化，动态实例因此不会
    ///     因为同名而共用占用与位姿记录；
    ///   - Client 只按 Host 广播的描述创建副本（publishNetwork=false，不会再发请求）；
    ///   - 晚加入先补货架快照（创建副本并登记），再由交互快照套位姿与占用。
    ///
    /// 单机（无会话）时 <see cref="TryRequestSpawn"/> / <see cref="TryRequestPlacement"/>
    /// 恒定返回 false，调用方直接走原来的本地生成/放置路径。
    /// </summary>
    public static class BpfRackAssemblyNetwork
    {
        private const string LogTag = "Bpf|RackNet";

        /// <summary>待应用描述的尝试上限，避免模板/步骤永远不就绪时无限重试。</summary>
        private const int PendingRetryLimit = 20;

        /// <summary>待应用描述的最长存活时间（秒）。</summary>
        private const float PendingMaxAgeSeconds = 30f;

        private struct PendingSpawn
        {
            public BpfRackAssemblyEntityPayload payload;
            public float firstSeen;
            public int attempts;
        }

        private static readonly List<TexCore_RackAssemblyController> Controllers =
            new List<TexCore_RackAssemblyController>();

        /// <summary>Client 侧：已登记过身份、但还没成功创建副本的描述。</summary>
        private static readonly Dictionary<ulong, PendingSpawn> PendingSpawns =
            new Dictionary<ulong, PendingSpawn>();

        /// <summary>两端：已知的动态实例（用于广播/快照重放的幂等判断）。</summary>
        private static readonly HashSet<ulong> KnownInstances = new HashSet<ulong>();

        /// <summary>Host 侧：已处理的召唤请求（按 senderClientId 分组去重）。</summary>
        private static readonly Dictionary<ulong, HashSet<ulong>> HandledRequests =
            new Dictionary<ulong, HashSet<ulong>>();

        private static ulong nextRuntimeInstanceId;
        private static ulong nextRequestId;
        private static float nextTickTime;
        private static bool snapshotRequestedOnce;

        // ------------------------------------------------------------ 会话与注册

        /// <summary>会话结束后复位计数器与缓存，避免下一局沿用上一局的实例 ID。</summary>
        public static void ResetSessionState()
        {
            nextRuntimeInstanceId = 0;
            nextRequestId = 0;
            nextTickTime = 0f;
            snapshotRequestedOnce = false;
            PendingSpawns.Clear();
            KnownInstances.Clear();
            HandledRequests.Clear();
        }

        /// <summary>会话结束/离开房间时清掉本机所有存活的动态实例（此时不再广播）。</summary>
        public static void DestroyAllLocalInstances()
        {
            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller != null)
                {
                    controller.ClearNetworkInstances();
                }
            }
        }

        public static void RegisterController(TexCore_RackAssemblyController controller)
        {
            if (controller != null && !Controllers.Contains(controller))
            {
                Controllers.Add(controller);
            }
        }

        public static void UnregisterController(TexCore_RackAssemblyController controller)
        {
            if (controller != null)
            {
                Controllers.Remove(controller);
            }
        }

        /// <summary>Host 分配的会话内唯一实例 ID；0 保留给静态场景对象。</summary>
        public static ulong AllocateRuntimeId()
        {
            nextRuntimeInstanceId++;
            if (nextRuntimeInstanceId == 0)
            {
                nextRuntimeInstanceId = 1;
            }

            return nextRuntimeInstanceId;
        }

        // ------------------------------------------------------------ 召唤

        /// <summary>
        /// 返回 true = 本次召唤已被网络层接管（调用方不要再本地生成）。
        /// Host 返回 false 表示由它本地执行并广播；单机返回 false 表示走原路径。
        /// </summary>
        public static bool TryRequestSpawn(
            TexCore_RackAssemblyController controller, string itemKey, bool tool)
        {
            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager))
            {
                return false; // 单机：原路径
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                NotifyBlocked("会话尚未进入协作阶段，暂不能召唤");
                return true; // 两端都别生成
            }

            if (manager.IsServer)
            {
                return false; // Host 本地权威生成
            }

            if (string.IsNullOrEmpty(itemKey))
            {
                return false;
            }

            if (manager.CustomMessagingManager == null)
            {
                // 会话已建立但消息通道不可用：宁可拦住，也不在 Client 本地留下没有权威来源的物体。
                NotifyBlocked("网络尚未就绪，暂不能召唤");
                return true;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null && !runtime.ClientSnapshotReady)
            {
                NotifyBlocked("正在同步房间状态，请稍候");
                return true;
            }

            string nodeName = controller != null && !string.IsNullOrEmpty(controller.NetworkNodeNameForCollaboration)
                ? controller.NetworkNodeNameForCollaboration
                : BpfStepAuthority.ActiveNodeName();
            string topicName = controller != null && !string.IsNullOrEmpty(controller.NetworkTopicNameForCollaboration)
                ? controller.NetworkTopicNameForCollaboration
                : BpfStepAuthority.ActiveTopicName();
            string moduleKey = nodeName == BpfCollaborationScope.M07 ? "M07" : "M06";

            BpfRackSpawnRequestPayload payload = new BpfRackSpawnRequestPayload
            {
                requestId = ++nextRequestId,
                nodeName = BpfCollabText.To64(nodeName),
                topicName = BpfCollabText.To64(topicName),
                itemKey = BpfCollabText.To64(itemKey),
                stepIndex = controller != null ? controller.ActiveStepIndex : -1,
                tool = tool,
                requestSeq = runtime != null ? runtime.NextClientRequestSeq() : 0,
                expectedStateVersion = runtime != null ? runtime.AppliedStateVersion : 0,
                actionKey = BpfCollabText.To64(moduleKey + "|RackSpawn|" + itemKey),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.RackSpawnRequest, writer, BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "spawn_requested",
                    "已请求召唤 " + itemKey + "（seq=" + payload.requestSeq + "）");
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "spawn_request_failed", e.Message);
            }

            return true;
        }

        /// <summary>Host 本地生成成功后广播描述；单机/客户端为空操作。</summary>
        public static void RegisterAndBroadcastSpawn(
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable item,
            GameObject spawned)
        {
            if (item == null || spawned == null || item.RuntimeInstanceId == 0)
            {
                return;
            }

            KnownInstances.Add(item.RuntimeInstanceId);
            PendingSpawns.Remove(item.RuntimeInstanceId);

            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager))
            {
                return;
            }

            if (!manager.IsServer || boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            SendSpawn(manager, controller, item, spawned);
        }

        /// <summary>Client 创建副本后登记；不会再回发召唤请求（抑制回声）。</summary>
        public static void RegisterReplica(
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable item,
            GameObject spawned,
            ulong runtimeInstanceId)
        {
            if (runtimeInstanceId == 0)
            {
                return;
            }

            KnownInstances.Add(runtimeInstanceId);
            PendingSpawns.Remove(runtimeInstanceId);
        }

        // ------------------------------------------------------------ 放置

        /// <summary>
        /// 返回 true = 已把放置请求交给 Host（调用方不得本地判定完成）。
        /// Host / 单机返回 false，由调用方执行原有的本地校验。
        /// </summary>
        public static bool TryRequestPlacement(
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable interactable)
        {
            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager))
            {
                return false;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                NotifyBlocked("会话尚未进入协作阶段，暂不能放置");
                return true;
            }

            if (manager.IsServer)
            {
                return false;
            }

            if (interactable == null)
            {
                return false;
            }

            if (manager.CustomMessagingManager == null)
            {
                // 通道不可用时同样不本地判定，避免 Client 自行推进步骤。
                NotifyBlocked("网络尚未就绪，暂不能放置");
                return true;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null && !runtime.ClientSnapshotReady)
            {
                NotifyBlocked("正在同步房间状态，请稍候");
                return true;
            }

            string nodeName = controller != null && !string.IsNullOrEmpty(controller.NetworkNodeNameForCollaboration)
                ? controller.NetworkNodeNameForCollaboration
                : BpfStepAuthority.ActiveNodeName();
            string topicName = controller != null && !string.IsNullOrEmpty(controller.NetworkTopicNameForCollaboration)
                ? controller.NetworkTopicNameForCollaboration
                : BpfStepAuthority.ActiveTopicName();
            string moduleKey = nodeName == BpfCollaborationScope.M07 ? "M07" : "M06";

            BpfRackPlacementRequestPayload payload = new BpfRackPlacementRequestPayload
            {
                runtimeInstanceId = interactable.RuntimeInstanceId,
                id = BpfObjectIds.For(interactable.gameObject),
                nodeName = BpfCollabText.To64(nodeName),
                topicName = BpfCollabText.To64(topicName),
                stepIndex = interactable.StepIndex,
                requestSeq = runtime != null ? runtime.NextClientRequestSeq() : 0,
                expectedStateVersion = runtime != null ? runtime.AppliedStateVersion : 0,
                actionKey = BpfCollabText.To64(moduleKey + "|RackPlacement"),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.RackPlacementRequest, writer, BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "placement_requested",
                    "已上报放置请求：" + payload.id);
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "placement_request_failed", e.Message);
            }

            return true;
        }

        /// <summary>Host 判定成功后广播权威结果；单机/客户端为空操作。</summary>
        public static void BroadcastPlacementResult(
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable interactable,
            int targetIndex,
            bool stepCompleted)
        {
            if (interactable == null)
            {
                return;
            }

            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager))
            {
                return;
            }

            if (!manager.IsServer || boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.LockHostTransform(interactable.transform);
            }

            BpfRackPlacementResultPayload payload = new BpfRackPlacementResultPayload
            {
                runtimeInstanceId = interactable.RuntimeInstanceId,
                id = BpfObjectIds.For(interactable.gameObject),
                nodeName = new FixedString64Bytes(controller != null ? controller.NetworkNodeName : string.Empty),
                topicName = new FixedString64Bytes(controller != null ? controller.NetworkTopicName : string.Empty),
                stepIndex = interactable.StepIndex,
                targetIndex = targetIndex,
                stepCompleted = stepCompleted,
                accepted = true,
                epoch = runtime != null ? runtime.SessionEpoch : 0,
                stateVersion = runtime != null ? runtime.StateVersion : 0,
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(512, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessageToAll(
                        BpfNetMessage.RackPlacementResult, writer, BpfNetSend.ReliableState);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "placement_result_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ 销毁

        /// <summary>
        /// 本地销毁某个动态实例时的统一出口。只有 Host 广播销毁；
        /// Client 收到广播后走 <see cref="HandleDespawn"/>，不会再回发。
        /// </summary>
        public static void Despawn(ulong runtimeInstanceId)
        {
            if (runtimeInstanceId == 0)
            {
                return;
            }

            KnownInstances.Remove(runtimeInstanceId);
            PendingSpawns.Remove(runtimeInstanceId);

            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager))
            {
                return;
            }

            if (!manager.IsServer || boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            BpfRackDespawnPayload payload = new BpfRackDespawnPayload
            {
                runtimeInstanceId = runtimeInstanceId,
                epoch = runtime != null ? runtime.SessionEpoch : 0,
                stateVersion = runtime != null ? runtime.StateVersion : 0,
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(64, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessageToAll(
                        BpfNetMessage.RackDespawn, writer, BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "despawn_sent", "已广播销毁实例 #" + runtimeInstanceId);
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "despawn_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ 晚加入 / 重试

        /// <summary>Host：采集所有存活动态实例，由运行时统一打包进快照事务。</summary>
        public static List<BpfRackAssemblyEntityPayload> CollectSnapshotEntities()
        {
            List<BpfRackAssemblyEntityPayload> entities =
                new List<BpfRackAssemblyEntityPayload>();
            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller == null)
                {
                    continue;
                }

                IReadOnlyList<GameObject> spawned = controller.SpawnedObjectsView;
                for (int i = 0; i < spawned.Count; i++)
                {
                    GameObject go = spawned[i];
                    if (go == null)
                    {
                        continue;
                    }

                    TexCore_RackAssemblyInteractable item =
                        go.GetComponent<TexCore_RackAssemblyInteractable>();
                    if (item == null || item.RuntimeInstanceId == 0)
                    {
                        continue;
                    }

                    entities.Add(Describe(controller, item, go));
                }
            }

            return entities;
        }

        /// <summary>兼容旧调用：交给运行时统一快照事务，不再独立发送。</summary>
        public static void SendSnapshotTo(ulong clientId)
        {
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.SendFullSnapshotTo(clientId);
            }
        }

        public static void SendSnapshotPart(ulong clientId, int epoch, string snapshotId, int version,
            int partIndex, int partCount, List<BpfRackAssemblyEntityPayload> entities)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer || manager.CustomMessagingManager == null)
            {
                return;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(16384, Allocator.Temp))
                {
                    int count = entities != null ? entities.Count : 0;
                    writer.WriteValueSafe(count);
                    writer.WriteValueSafe(epoch);
                    writer.WriteValueSafe(BpfCollabText.To64(snapshotId));
                    writer.WriteValueSafe(version);
                    writer.WriteValueSafe(partIndex);
                    writer.WriteValueSafe(partCount);
                    for (int i = 0; i < count; i++)
                    {
                        writer.WriteNetworkSerializable(entities[i]);
                    }

                    manager.CustomMessagingManager.SendNamedMessage(BpfNetMessage.RackSnapshot,
                        clientId, writer, BpfNetSend.ReliableState);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_send_failed", e.Message);
            }
        }

        /// <summary>快照事务提交时应用暂存货架列表并移除多余本地副本。</summary>
        public static void ApplySnapshotEntities(List<BpfRackAssemblyEntityPayload> entities)
        {
            HashSet<ulong> keep = new HashSet<ulong>();
            if (entities != null)
            {
                for (int i = 0; i < entities.Count; i++)
                {
                    keep.Add(entities[i].runtimeInstanceId);
                    ApplyOrQueueSpawn(entities[i]);
                }
            }

            List<ulong> existing = new List<ulong>(KnownInstances);
            for (int i = 0; i < existing.Count; i++)
            {
                ulong id = existing[i];
                if (keep.Contains(id) || PendingSpawns.ContainsKey(id))
                {
                    continue;
                }

                KnownInstances.Remove(id);
                for (int c = 0; c < Controllers.Count; c++)
                {
                    TexCore_RackAssemblyController controller = Controllers[c];
                    if (controller == null)
                    {
                        continue;
                    }

                    GameObject target = controller.FindSpawnedObject(id);
                    if (target != null)
                    {
                        controller.RemoveReplicatedObject(target);
                        break;
                    }
                }
            }
        }

        /// <summary>步骤激活/切题后重试一次（由控制器在 ActivateStep 末尾调用）。</summary>
        public static void ApplyPendingForStep(TexCore_RackAssemblyController controller)
        {
            TryApplyPending(false);
        }

        /// <summary>Client 主动补拉快照：转交统一运行时处理。</summary>
        public static void RequestSnapshotFromHost()
        {
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.RequestSnapshotNow(BpfSnapshotRequestReason.SceneReady);
            }
        }

        /// <summary>Client 周期重试，覆盖“控制器就绪但没有再次 ActivateStep”的时序。</summary>
        public static void Tick()
        {
            if (PendingSpawns.Count == 0)
            {
                return;
            }

            if (Time.time < nextTickTime)
            {
                return;
            }

            nextTickTime = Time.time + 0.5f;
            TryApplyPending(true);
        }

        private static void TryApplyPending(bool enforceBounds)
        {
            if (PendingSpawns.Count == 0)
            {
                return;
            }

            List<ulong> ids = new List<ulong>(PendingSpawns.Keys);
            for (int i = 0; i < ids.Count; i++)
            {
                ulong id = ids[i];
                PendingSpawn pending;
                if (!PendingSpawns.TryGetValue(id, out pending))
                {
                    continue;
                }

                if (TryApplySpawn(pending.payload))
                {
                    KnownInstances.Add(id);
                    PendingSpawns.Remove(id);
                    BpfNetLog.Info(LogTag, "pending_applied", "延迟创建副本 #" + id);
                    continue;
                }

                if (!enforceBounds)
                {
                    continue;
                }

                pending.attempts++;
                if (pending.attempts > PendingRetryLimit
                    || Time.time - pending.firstSeen > PendingMaxAgeSeconds)
                {
                    PendingSpawns.Remove(id);
                    BpfNetLog.Warning(LogTag, "pending_dropped",
                        "丢弃无法应用的货架实例 #" + id + "（尝试 " + pending.attempts + " 次）");
                    continue;
                }

                PendingSpawns[id] = pending;
            }
        }

        // ------------------------------------------------------------ 消息处理

        /// <summary>Host：收到某客户端的召唤请求。</summary>
        public static void HandleSpawnRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackSpawnRequestPayload payload);

            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager)
                || !manager.IsServer)
            {
                return;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                SendSpawnResult(manager, senderClientId, payload.requestId, false, "会话尚未进入协作阶段");
                return;
            }

            string itemKey = payload.itemKey.ToString();
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (payload.requestSeq > 0 && runtime != null)
            {
                runtime.SyncHostStateIfNeeded();
                BpfRequestEnvelope envelope = new BpfRequestEnvelope
                {
                    SenderClientId = senderClientId,
                    RequestSeq = payload.requestSeq,
                    ExpectedStateVersion = payload.expectedStateVersion,
                    Operation = BpfOperationKind.ModuleAction,
                    ActionKey = payload.actionKey.ToString(),
                    NodeName = payload.nodeName.ToString(),
                    TopicName = payload.topicName.ToString(),
                    StepIndex = payload.stepIndex,
                    InputData = itemKey,
                    SpecialState = payload.tool ? "tool" : "part",
                };

                BpfRequestOutcome outcome = runtime.EvaluateHostClientRequest(envelope, req =>
                {
                    TexCore_RackAssemblyController controller = FindSpawnController(
                        payload.nodeName.ToString(), payload.topicName.ToString(),
                        payload.stepIndex, itemKey, payload.tool);
                    if (controller == null)
                    {
                        return BpfAuthorityExecutionResult.Reject("当前步骤不接受" + itemKey);
                    }

                    bool spawned = controller.SpawnFromNetworkRequest(itemKey, payload.tool);
                    return spawned
                        ? BpfAuthorityExecutionResult.Ok(true, itemKey)
                        : BpfAuthorityExecutionResult.Reject("生成失败");
                });

                SendSpawnResult(manager, senderClientId, payload.requestId, outcome.Accepted,
                    outcome.Accepted ? string.Empty : outcome.Reason);
                BpfNetLog.Info(LogTag, "spawn_request_evaluated",
                    "clientId=" + senderClientId + " 召唤 " + itemKey + " seq=" + payload.requestSeq
                    + " accepted=" + outcome.Accepted + (outcome.IsDuplicate ? " (duplicate)" : string.Empty));
                return;
            }

            if (!MarkRequestHandled(senderClientId, payload.requestId))
            {
                BpfNetLog.Warning(LogTag, "spawn_request_duplicate",
                    "忽略重复召唤请求 sender=" + senderClientId + " requestId=" + payload.requestId);
                return;
            }

            TexCore_RackAssemblyController legacyController = FindSpawnController(
                payload.nodeName.ToString(), payload.topicName.ToString(),
                payload.stepIndex, itemKey, payload.tool);

            if (legacyController == null)
            {
                SendSpawnResult(manager, senderClientId, payload.requestId, false,
                    "当前步骤不接受" + itemKey);
                return;
            }

            bool ok = legacyController.SpawnFromNetworkRequest(itemKey, payload.tool);
            SendSpawnResult(manager, senderClientId, payload.requestId, ok,
                ok ? string.Empty : "生成失败");

            BpfNetLog.Info(LogTag, "spawn_request_executed",
                "Host 代 clientId=" + senderClientId + " 召唤 " + itemKey + " -> " + ok);
        }

        /// <summary>Client：收到 Host 的权威生成描述（实时广播）。</summary>
        public static void HandleSpawn(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackAssemblyEntityPayload payload);

            if (BlockOnServer("spawn"))
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                if (runtime.ShouldDropStaleAuthoritative(payload.epoch, payload.stateVersion))
                {
                    return;
                }

                runtime.DeferWhileStaging(() =>
                {
                    if (!runtime.ShouldDropStaleAuthoritative(payload.epoch, payload.stateVersion))
                    {
                        ApplyOrQueueSpawn(payload);
                    }
                });
                return;
            }

            ApplyOrQueueSpawn(payload);
        }

        public static void HandleSpawnResult(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackSpawnResultPayload payload);

            if (payload.accepted)
            {
                return;
            }

            string reason = payload.reason.ToString();
            NotifyBlocked(string.IsNullOrEmpty(reason) ? "召唤被拒绝" : reason);
            BpfNetLog.Warning(LogTag, "spawn_rejected",
                "召唤请求被 Host 拒绝：" + reason);
        }

        /// <summary>Client：晚加入货架快照分片，交由运行时快照事务暂存后原子应用。</summary>
        public static void HandleSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out int count);
            reader.ReadValueSafe(out int epoch);
            reader.ReadValueSafe(out FixedString64Bytes snapshotId);
            reader.ReadValueSafe(out int version);
            reader.ReadValueSafe(out int partIndex);
            reader.ReadValueSafe(out int partCount);

            if (BlockOnServer("snapshot"))
            {
                return;
            }

            List<BpfRackAssemblyEntityPayload> items =
                new List<BpfRackAssemblyEntityPayload>(Mathf.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                reader.ReadNetworkSerializable(out BpfRackAssemblyEntityPayload payload);
                items.Add(payload);
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.HandleRackSnapshotSection(epoch, snapshotId.ToString(), version,
                    partIndex, partCount, items);
            }
        }

        public static void HandleDespawn(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackDespawnPayload payload);

            if (BlockOnServer("despawn"))
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                if (runtime.ShouldDropStaleAuthoritative(payload.epoch, payload.stateVersion))
                {
                    return;
                }

                runtime.DeferWhileStaging(() => ApplyDespawnPayload(payload));
                return;
            }

            ApplyDespawnPayload(payload);
        }

        private static void ApplyDespawnPayload(BpfRackDespawnPayload payload)
        {
            ulong id = payload.runtimeInstanceId;
            KnownInstances.Remove(id);
            PendingSpawns.Remove(id);

            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller == null)
                {
                    continue;
                }

                GameObject target = controller.FindSpawnedObject(id);
                if (target != null)
                {
                    controller.RemoveReplicatedObject(target);
                    BpfNetLog.Info(LogTag, "replica_destroyed", "已销毁副本 #" + id);
                    return;
                }
            }
        }

        /// <summary>Host：收到某客户端的放置请求，自行校验后执行原完成逻辑。</summary>
        public static void HandlePlacementRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackPlacementRequestPayload payload);

            if (!TryGetSession(out BpfNetworkBootstrap boot, out NetworkManager manager)
                || !manager.IsServer)
            {
                return;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (payload.requestSeq > 0 && runtime != null)
            {
                runtime.SyncHostStateIfNeeded();
                BpfRequestEnvelope envelope = new BpfRequestEnvelope
                {
                    SenderClientId = senderClientId,
                    RequestSeq = payload.requestSeq,
                    ExpectedStateVersion = payload.expectedStateVersion,
                    Operation = BpfOperationKind.Placement,
                    ActionKey = payload.actionKey.ToString(),
                    NodeName = payload.nodeName.ToString(),
                    TopicName = payload.topicName.ToString(),
                    StepIndex = payload.stepIndex,
                    ObjectId = payload.id,
                    InputData = payload.runtimeInstanceId.ToString(),
                };

                BpfRequestOutcome outcome = runtime.EvaluateHostClientRequest(envelope, req =>
                {
                    TexCore_RackAssemblyController controller = FindEntityController(
                        payload.runtimeInstanceId, payload.nodeName.ToString(),
                        payload.topicName.ToString(), payload.stepIndex);
                    TexCore_RackAssemblyInteractable item = ResolvePlacementItem(controller, payload);
                    if (item == null)
                    {
                        return BpfAuthorityExecutionResult.Reject("placement_target_missing");
                    }

                    return controller.TryCompleteTargetFromNetwork(item)
                        ? BpfAuthorityExecutionResult.Ok(true, payload.runtimeInstanceId.ToString())
                        : BpfAuthorityExecutionResult.Reject("placement_rejected");
                });

                if (!outcome.Accepted && !outcome.IsDuplicate)
                {
                    SendPlacementRejected(manager, senderClientId, payload);
                }

                BpfNetLog.Info(LogTag, "placement_request_evaluated",
                    "clientId=" + senderClientId + " seq=" + payload.requestSeq
                    + " accepted=" + outcome.Accepted + (outcome.IsDuplicate ? " (duplicate)" : string.Empty));
                return;
            }

            TexCore_RackAssemblyController legacyController = FindEntityController(
                payload.runtimeInstanceId, payload.nodeName.ToString(),
                payload.topicName.ToString(), payload.stepIndex);
            TexCore_RackAssemblyInteractable legacyItem = ResolvePlacementItem(legacyController, payload);

            if (legacyItem == null)
            {
                BpfNetLog.Warning(LogTag, "placement_target_missing",
                    "找不到放置目标 #" + payload.runtimeInstanceId + "（sender=" + senderClientId + "）");
                return;
            }

            if (legacyController.TryCompleteTargetFromNetwork(legacyItem))
            {
                return; // 成功路径已由 TryCompleteTargetLocal 广播 accepted=true
            }

            SendPlacementRejected(manager, senderClientId, payload);
        }

        private static TexCore_RackAssemblyInteractable ResolvePlacementItem(
            TexCore_RackAssemblyController controller, in BpfRackPlacementRequestPayload payload)
        {
            if (controller == null)
            {
                return null;
            }

            GameObject go = payload.runtimeInstanceId != 0
                ? controller.FindSpawnedObject(payload.runtimeInstanceId)
                : null;

            // 完成后的整架对象是预置场景对象（实例 ID 为 0），按静态 ID 匹配。
            if (go == null && payload.runtimeInstanceId == 0 && controller.CompleteAssemblyView != null)
            {
                GameObject assembly = controller.CompleteAssemblyView.gameObject;
                if (BpfObjectIds.For(assembly).Equals(payload.id))
                {
                    go = assembly;
                }
            }

            return go != null ? go.GetComponent<TexCore_RackAssemblyInteractable>() : null;
        }

        private static void SendPlacementRejected(NetworkManager manager, ulong senderClientId,
            in BpfRackPlacementRequestPayload payload)
        {
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            BpfRackPlacementResultPayload rejected = new BpfRackPlacementResultPayload
            {
                runtimeInstanceId = payload.runtimeInstanceId,
                id = payload.id,
                nodeName = payload.nodeName,
                topicName = payload.topicName,
                stepIndex = payload.stepIndex,
                targetIndex = -1,
                stepCompleted = false,
                accepted = false,
                epoch = runtime != null ? runtime.SessionEpoch : 0,
                stateVersion = runtime != null ? runtime.StateVersion : 0,
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(512, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(rejected);
                    manager.CustomMessagingManager.SendNamedMessage(
                        BpfNetMessage.RackPlacementResult, senderClientId, writer,
                        BpfNetSend.ReliableState);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "placement_reject_failed", e.Message);
            }
        }

        /// <summary>Client：套用 Host 的权威放置结果（不自行推进步骤）。</summary>
        public static void HandlePlacementResult(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfRackPlacementResultPayload payload);

            if (BlockOnServer("placement_result"))
            {
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                if (runtime.ShouldDropStaleAuthoritative(payload.epoch, payload.stateVersion))
                {
                    return;
                }

                runtime.DeferWhileStaging(() =>
                {
                    if (!runtime.ShouldDropStaleAuthoritative(payload.epoch, payload.stateVersion))
                    {
                        ApplyPlacementResultPayload(payload);
                    }
                });
                return;
            }

            ApplyPlacementResultPayload(payload);
        }

        private static void ApplyPlacementResultPayload(BpfRackPlacementResultPayload payload)
        {
            if (!payload.accepted)
            {
                NotifyBlocked("放置未被主机接受");
                return;
            }

            TexCore_RackAssemblyController controller = FindEntityController(
                payload.runtimeInstanceId, payload.nodeName.ToString(),
                payload.topicName.ToString(), payload.stepIndex);

            if (controller == null)
            {
                BpfNetLog.Warning(LogTag, "placement_context_missing",
                    "没有匹配的货架控制器，丢弃放置结果 #" + payload.runtimeInstanceId);
                return;
            }

            controller.ApplyNetworkPlacement(payload);
        }

        // ------------------------------------------------------------ 内部工具

        private static bool TryGetSession(
            out BpfNetworkBootstrap boot, out NetworkManager manager)
        {
            boot = BpfNetworkBootstrap.Instance;
            manager = boot != null ? boot.NetworkManager : null;
            return boot != null
                && boot.RoomService != null
                && boot.RoomService.IsInRoom
                && manager != null
                && manager.IsListening;
        }

        /// <summary>Host 本机会收到自己发出的全员广播，这里统一跳过。</summary>
        private static bool BlockOnServer(string channel)
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsListening)
            {
                return true;
            }

            if (manager.IsServer)
            {
                BpfNetLog.Info(LogTag, "server_echo_skipped", "跳过 Host 自己的广播回声：" + channel);
                return true;
            }

            return false;
        }

        private static void ApplyOrQueueSpawn(BpfRackAssemblyEntityPayload payload)
        {
            ulong id = payload.runtimeInstanceId;
            if (id == 0 || KnownInstances.Contains(id))
            {
                return; // 未知身份或重复广播/重复快照
            }

            if (TryApplySpawn(payload))
            {
                KnownInstances.Add(id);
                PendingSpawns.Remove(id);
                return;
            }

            if (!PendingSpawns.ContainsKey(id))
            {
                PendingSpawns[id] = new PendingSpawn
                {
                    payload = payload,
                    firstSeen = Time.time,
                    attempts = 0,
                };
                BpfNetLog.Info(LogTag, "pending_queued",
                    "步骤/模板未就绪，暂存货架实例 #" + id);
            }
        }

        private static bool TryApplySpawn(BpfRackAssemblyEntityPayload payload)
        {
            string nodeName = payload.nodeName.ToString();
            string topicName = payload.topicName.ToString();

            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            Vector3 rawPosition = new Vector3(payload.posX, payload.posY, payload.posZ);
            Quaternion rawRotation = new Quaternion(
                payload.rotX, payload.rotY, payload.rotZ, payload.rotW).normalized;

            Vector3 localPosition = transform.valid
                ? transform.ApplyInverseToPosition(rawPosition)
                : rawPosition;
            Quaternion localRotation = transform.valid
                ? transform.ApplyInverseToRotation(rawRotation)
                : rawRotation;

            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller == null
                    || !controller.MatchesNetworkContext(nodeName, topicName, payload.stepIndex))
                {
                    continue;
                }

                if (controller.ApplyNetworkSpawn(payload, localPosition, localRotation))
                {
                    return true;
                }
            }

            return false;
        }

        private static TexCore_RackAssemblyController FindSpawnController(
            string nodeName, string topicName, int stepIndex, string itemKey, bool tool)
        {
            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller == null
                    || !controller.MatchesNetworkContext(nodeName, topicName, stepIndex))
                {
                    continue;
                }

                if (controller.CanSpawnFromNetwork(itemKey, tool))
                {
                    return controller;
                }
            }

            return null;
        }

        private static TexCore_RackAssemblyController FindEntityController(
            ulong runtimeInstanceId, string nodeName, string topicName, int stepIndex)
        {
            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller == null)
                {
                    continue;
                }

                if (controller.FindSpawnedObject(runtimeInstanceId) != null)
                {
                    return controller;
                }
            }

            // 对象还没创建（快照未应用）时退化为上下文匹配，交给控制器再判一次。
            for (int c = 0; c < Controllers.Count; c++)
            {
                TexCore_RackAssemblyController controller = Controllers[c];
                if (controller != null
                    && controller.MatchesNetworkContext(nodeName, topicName, stepIndex))
                {
                    return controller;
                }
            }

            return null;
        }

        private static BpfRackAssemblyEntityPayload Describe(
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable item,
            GameObject spawned)
        {
            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            Vector3 position = transform.valid
                ? transform.ApplyToPosition(spawned.transform.position)
                : spawned.transform.position;
            Quaternion rotation = transform.valid
                ? transform.ApplyToRotation(spawned.transform.rotation)
                : spawned.transform.rotation;

            bool held = false;
            ulong owner = 0;
            if (BpfObjectStateRegistry.TryGet(BpfObjectIds.For(spawned), out BpfObjectState state))
            {
                held = state.used;
                owner = state.ownerClientId;
            }

            return new BpfRackAssemblyEntityPayload
            {
                runtimeInstanceId = item.RuntimeInstanceId,
                sceneName = new FixedString64Bytes(spawned.scene.name),
                objectName = new FixedString64Bytes(spawned.name),
                nodeName = new FixedString64Bytes(
                    controller != null ? controller.NetworkNodeName : string.Empty),
                topicName = new FixedString64Bytes(
                    controller != null ? controller.NetworkTopicName : string.Empty),
                itemKey = new FixedString64Bytes(item.ItemKey ?? string.Empty),
                stepIndex = item.StepIndex,
                tool = item.IsTool,
                posX = position.x,
                posY = position.y,
                posZ = position.z,
                rotX = rotation.x,
                rotY = rotation.y,
                rotZ = rotation.z,
                rotW = rotation.w,
                held = held,
                ownerClientId = owner,
            };
        }

        private static bool MarkRequestHandled(ulong senderClientId, ulong requestId)
        {
            HashSet<ulong> handled;
            if (!HandledRequests.TryGetValue(senderClientId, out handled))
            {
                handled = new HashSet<ulong>();
                HandledRequests.Add(senderClientId, handled);
            }

            if (!handled.Add(requestId))
            {
                return false;
            }

            // 简单封顶，避免长时间会话无限增长；超出后只保留最近一段。
            if (handled.Count > 128)
            {
                handled.Clear();
                handled.Add(requestId);
            }

            return true;
        }

        private static void SendSpawn(
            NetworkManager manager,
            TexCore_RackAssemblyController controller,
            TexCore_RackAssemblyInteractable item,
            GameObject spawned)
        {
            BpfRackAssemblyEntityPayload payload = Describe(controller, item, spawned);
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            payload.epoch = runtime != null ? runtime.SessionEpoch : 0;
            payload.stateVersion = runtime != null ? runtime.StateVersion : 0;

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(512, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessageToAll(
                        BpfNetMessage.RackSpawn, writer, BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "spawn_broadcast",
                    "已广播生成 " + payload.itemKey + " #" + payload.runtimeInstanceId);
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "spawn_broadcast_failed", e.Message);
            }
        }

        private static void SendSpawnResult(
            NetworkManager manager, ulong clientId, ulong requestId, bool accepted, string reason)
        {
            BpfRackSpawnResultPayload payload = new BpfRackSpawnResultPayload
            {
                requestId = requestId,
                accepted = accepted,
                reason = new FixedString128Bytes(reason ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessage(
                        BpfNetMessage.RackSpawnResult, clientId, writer, BpfNetSend.ReliableState);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "spawn_result_failed", e.Message);
            }
        }

        private static void NotifyBlocked(string message)
        {
            TexCore_EventCenter.Broadcast<string, float>(
                TexCore_EventType.显示提示, message, 1.5f);
        }
    }
}
