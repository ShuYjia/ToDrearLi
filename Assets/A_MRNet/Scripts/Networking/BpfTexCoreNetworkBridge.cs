using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// TexCore 业务桥接：把业务点击收口到"Client 只发请求、Host 裁决执行"。
    ///
    /// 挂接方式（最小侵入）：
    ///   TexCore_BusinessManager.ClickInterceptor = HandleClick
    /// 单机（无会话）时拦截器返回 false，业务点击仍走原来的本地分发，
    /// 行为与改造前逐字节一致。
    ///
    /// 联机且已进入协作阶段（Playing）时：
    ///   Client → 发 InteractionRequest（带节点/题目/步骤/层级路径），本地不执行；
    ///   Host   → 收到请求，按 senderClientId 仲裁，定位请求方当前题目内的目标，
    ///             补上该端的步骤完成状态，执行原业务逻辑，再镜像面板状态。
    /// 未校准/未完成（非 Playing）→ 直接拦住并提示，业务操作不生效。
    ///
    /// 分数只由 Host 计算：Client 从不执行业务分发，只接收镜像后的状态。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfTexCoreNetworkBridge : MonoBehaviour
    {
        private const string LogTag = "Bpf|TexCoreBridge";

        [Tooltip("面板状态镜像间隔（秒）。")]
        [SerializeField] private float mirrorInterval = 0.5f;

        [Tooltip("晚加入补齐的重试间隔（秒）。")]
        [SerializeField] private float snapshotRetryInterval = 2f;

        public static BpfTexCoreNetworkBridge Instance { get; private set; }

        /// <summary>诊断用：Host 放行执行（含代客户端执行）的业务点击次数。</summary>
        public static int ClickExecuted { get; private set; }

        /// <summary>诊断用：被拦截器拒绝的点击次数（占用冲突 / 阶段不符 / 题目不匹配）。</summary>
        public static int ClickRejected { get; private set; }

        /// <summary>
        /// Host 代客户端执行业务点击时置位。占用表里 owner 是请求方客户端，
        /// 不置位的话 Host 本机这次重入会被自己的仲裁拒掉——业务分发永远
        /// 不会真正执行（分数/步骤都不动）。
        /// </summary>
        private static bool executingForClient;

        private float nextMirrorTime;
        private int stateEpoch;
        private int lastMirroredEpoch = -1;

        // Client 侧：收到的最新面板状态（等本地面板就绪后套用）
        private bool hasRemoteTopicState;
        private BpfTopicStatePayload remoteTopicState;

        // Client 侧：晚加入补齐请求
        private bool snapshotRequested;
        private float nextSnapshotRequestTime;
        private int snapshotRequestCount;

        // Client 侧：切题节流（避免题目加载失败时每帧重试）
        private string lastSwitchTarget;
        private float lastSwitchTime;

        private void Awake()
        {
            Instance = this;
            TexCore_BusinessManager.ClickInterceptor = HandleClick;
            BpfNetLog.Info(LogTag, "interceptor_installed", "业务点击拦截器已安装");
        }

        private void OnDestroy()
        {
            if (TexCore_BusinessManager.ClickInterceptor != null
                && TexCore_BusinessManager.ClickInterceptor.Equals((System.Func<GameObject, string, bool>)HandleClick))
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
                MirrorTopicStateToClients();
            }
            else
            {
                RequestLateJoinSnapshot(boot);
                // 货架动态副本可能在步骤就绪前就收到描述，这里做有界重试。
                BpfRackAssemblyNetwork.Tick();
                ApplyRemoteTopicState();
            }
        }

        /// <summary>会话结束后复位镜像/快照状态，避免下次建房沿用上一局的旧值。</summary>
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

        // ------------------------------------------------------------ 点击

        /// <summary>
        /// 业务点击收口。返回 true = 已由网络层接管（本地不要执行原逻辑）。
        /// </summary>
        private bool HandleClick(GameObject interactionObj, string sceneName)
        {
            // Host 代客户端执行的重入：占用表里 owner 是请求方客户端，
            // 不走下面的仲裁（否则会被自己拒掉），直接放行给原逻辑。
            // 阶段门由 HandleInteractionRequest 负责。
            if (executingForClient)
            {
                ClickExecuted++;
                return false;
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

            // 未校准/未完成：拦住业务操作，避免两端各自算分
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "click_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，业务操作暂不可用（需先完成校准）");
                ClickRejected++;
                return true;
            }

            // 统一走 ID 工厂：同名可抓取物会带上层级路径，否则 03 里多个同名物体
            // 会共用一条占用记录（Host 侧表现为“已被占用”，抓取/点击互相顶掉）。
            BpfObjectId id = BpfObjectIds.For(
                interactionObj, sceneName ?? SceneManager.GetActiveScene().name);

            if (manager.IsHost)
            {
                // Host：只检查是否被某个 Client 占用（抓取中），不为自己登记占用。
                // 点击是一次性触发，若登记 used=true 且不释放，Client 之后对同一
                // 对象的请求会被 HandleInteractionRequest 永久拒绝。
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
                return false; // 放行：交给 TexCore 原逻辑执行
            }

            // Client：只发请求，本地不执行
            SendInteractionRequest(interactionObj, id, "click");

            // 本机点击反馈：请求已上报，原逻辑不在本机跑，补一次本地交互音
            PlayLocalClickFeedback();
            return true;
        }

        private void SendInteractionRequest(GameObject target, BpfObjectId id, string reason)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance.NetworkManager;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
                return;
            }

            BpfInteractionRequestPayload payload = BuildRequestPayload(manager, target, id, reason);

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    // 请求只到 Host（NGO 客户端不能群发），见 BpfNetSend。
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.InteractionRequest, writer, NetworkDelivery.Reliable);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "request_failed", e.Message);
            }
        }

        /// <summary>
        /// 步骤脚本在本地完成之前调用：把「这一步完成了」的请求交给 Host。
        /// 本地状态由调用方保持不动，等 Host 执行后的面板状态镜像追平。
        /// </summary>
        public static void SendStepCompletionRequest(GameObject reporter, string reason)
        {
            if (Instance == null)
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

            if (reporter == null)
            {
                return;
            }

            // 客户端在等镜像期间仍可重复触发同一报告器（步骤还是 active），
            // 这里按对象做 0.6s 节流，避免 Host 把同一步骤执行多次。
            if (!Instance.ConsumeStepRequestSlot(reporter))
            {
                return;
            }

            BpfObjectId id = BpfObjectIds.For(reporter);
            Instance.SendInteractionRequest(reporter, id, reason ?? "step");
            PlayLocalClickFeedback();
        }

        private readonly Dictionary<int, float> lastStepRequestTimes = new Dictionary<int, float>();

        private bool ConsumeStepRequestSlot(GameObject reporter)
        {
            int key = reporter.GetInstanceID();
            float last;
            if (lastStepRequestTimes.TryGetValue(key, out last)
                && Time.time - last < 0.6f)
            {
                return false;
            }

            lastStepRequestTimes[key] = Time.time;
            return true;
        }

        private static BpfInteractionRequestPayload BuildRequestPayload(
            NetworkManager manager, GameObject target, BpfObjectId id, string reason)
        {
            return new BpfInteractionRequestPayload
            {
                clientId = manager.LocalClientId,
                id = id,
                nodeName = new FixedString64Bytes(BpfStepAuthority.ActiveNodeName()),
                topicName = new FixedString64Bytes(BpfStepAuthority.ActiveTopicName()),
                stepIndex = BpfStepAuthority.ActiveStepIndex(),
                targetPath = new FixedString512Bytes(
                    BpfStepAuthority.BuildPath(target != null ? target.transform : null)),
            };
        }

        /// <summary>
        /// Client 点击被网络层接管时补一次本地交互音。
        /// 原逻辑不在本机执行，点击音也不会响——不补的话用户"点了没反应"。
        /// 走 TexCore 事件中心，单机/联机行为都不变。
        /// </summary>
        private static void PlayLocalClickFeedback()
        {
            TexCore_EventCenter.Broadcast<string>(TexCore_EventType.交互音频, "Click");
        }

        // ------------------------------------------------------------ 消息

        /// <summary>
        /// Host 收到某端的点击/步骤完成请求：定位目标、补步骤状态、执行原逻辑，
        /// 再把结果镜像出去。请求来源一律取 NGO 的 senderClientId。
        /// </summary>
        public static void HandleInteractionRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfInteractionRequestPayload payload);

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            // 阶段门：客户端本地拦截已经挡过一轮，这里再挡乱序/伪造消息。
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

            // 题目身份校验：请求必须来自当前活动题目，旧题目的延迟包直接丢弃。
            PanelTopicBase activePanel = BpfStepAuthority.ResolveActiveTopicPanel();
            string activeTopic = activePanel != null && activePanel.datas != null
                ? activePanel.datas.name
                : string.Empty;
            string requestTopic = payload.topicName.ToString();
            if (!string.IsNullOrEmpty(requestTopic) && !string.IsNullOrEmpty(activeTopic)
                && requestTopic != activeTopic)
            {
                BpfNetLog.Warning(LogTag, "request_stale_topic",
                    "拒绝来自旧题目的请求：请求题目=" + requestTopic + " 当前题目=" + activeTopic);
                ClickRejected++;
                return;
            }

            // 仲裁
            if (BpfObjectStateRegistry.TryGet(payload.id, out BpfObjectState existing)
                && existing.used)
            {
                BpfNetLog.Warning(LogTag, "request_rejected",
                    "对象已占用，拒绝 clientId=" + senderClientId + " 的点击：" + payload.id);
                return;
            }

            GameObject target = ResolveTarget(payload, activePanel);
            if (target == null)
            {
                BpfNetLog.Warning(LogTag, "target_missing",
                    "Host 找不到点击目标：" + payload.id
                    + "（path=" + payload.targetPath + "）");
                return;
            }

            BpfObjectStateRegistry.Set(payload.id, true, senderClientId, existing.value + 1);

            // 先把「该端完成了这一步」补到 Host 本机的同一份报告器上，
            // 否则 Host 的步骤状态与 Client 的操作结果会分叉。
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

                // 点击是一次性触发：执行完立即释放占用，否则该对象此后只属于
                // 第一个点击者，其他端再也推不动同一步骤。
                BpfObjectStateRegistry.Set(payload.id, false, 0, existing.value + 1);
            }

            BpfNetLog.Info(LogTag, "request_executed",
                "Host 代 clientId=" + senderClientId + " 执行：" + payload.id);

            // 立刻镜像一次，避免等下一个 0.5s 周期
            if (Instance != null)
            {
                Instance.MirrorTopicStateToClients();
            }
        }

        /// <summary>
        /// Host 侧目标定位，按可靠性从高到低：
        ///   1. 活动题目子树内按 层级路径 → 名字 查（03 里同名对象分布在不同题目实例）；
        ///   2. 全局层级路径；
        ///   3. 全局按名字（章节栏等题目外的 UI，保留改造前行为）。
        /// </summary>
        private static GameObject ResolveTarget(
            BpfInteractionRequestPayload payload, PanelTopicBase activePanel)
        {
            string name = payload.id.objectName.ToString();
            string path = payload.targetPath.ToString();
            if (string.IsNullOrEmpty(path))
            {
                // 非点击入口（步骤完成请求）可能只带身份里的层级路径。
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

        /// <summary>Client 收到面板状态镜像。</summary>
        public static void HandleTopicState(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfTopicStatePayload payload);

            if (Instance == null)
            {
                return;
            }

            if (payload.epoch < Instance.lastMirroredEpoch)
            {
                return; // 乱序旧包
            }

            Instance.lastMirroredEpoch = payload.epoch;
            Instance.remoteTopicState = payload;
            Instance.hasRemoteTopicState = true;
        }

        // ------------------------------------------------------------ 镜像

        private void MirrorTopicStateToClients()
        {
            if (Time.time < nextMirrorTime)
            {
                return;
            }

            nextMirrorTime = Time.time + mirrorInterval;
            SendTopicStateToAll();
        }

        private void SendTopicStateToAll()
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
            {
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
                // 题目名取面板自身的数据类名（TexCore_DataClass.name）；
                // DataClass_Topic 继承的 SelfDataBase 没有名字字段。
                topicName = new FixedString64Bytes(panel != null && panel.datas != null
                    ? panel.datas.name ?? string.Empty
                    : string.Empty),
                nodeName = new FixedString64Bytes(panel != null && panel.controlPlane != null
                    && panel.controlPlane.datas != null
                    ? panel.controlPlane.datas.name ?? string.Empty
                    : string.Empty),
                selection = new FixedString512Bytes(
                    panel != null ? panel.BuildSelectionState() : string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    messaging.SendNamedMessageToAll(
                        BpfNetMessage.TopicState, writer, NetworkDelivery.Unreliable);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "mirror_failed", e.Message);
            }
        }

        /// <summary>Client：把镜像到的状态套到本地活动面板上。</summary>
        private void ApplyRemoteTopicState()
        {
            if (!hasRemoteTopicState)
            {
                return;
            }

            string remoteTopic = remoteTopicState.topicName.ToString();
            PanelTopicBase panel = BpfStepAuthority.ResolveActiveTopicPanel();

            bool topicMismatch = panel != null && panel.datas != null
                && !string.IsNullOrEmpty(remoteTopic) && panel.datas.name != remoteTopic;

            // 晚加入/落后：镜像指向的题目与本地活动题目不同，先切题。
            // 切不过去时必须原样返回，不能把别的题目的状态套到当前面板上。
            if (panel == null || topicMismatch)
            {
                TrySwitchTopic(remoteTopicState.nodeName.ToString(), remoteTopic);
                return;
            }

            panel.ApplyNetworkState(
                remoteTopicState.stepIndex,
                remoteTopicState.haveScore,
                remoteTopicState.errorNum,
                remoteTopicState.isSubmit,
                remoteTopicState.selection.ToString());
        }

        /// <summary>
        /// Client 侧按 Host 的节点/题目名切换本地题目。带节流：同一目标 1 秒内只试一次，
        /// 避免题目加载失败时每帧重建。
        /// </summary>
        private bool TrySwitchTopic(string nodeName, string topicName)
        {
            if (string.IsNullOrEmpty(topicName))
            {
                return false;
            }

            string key = nodeName + "/" + topicName;
            if (key == lastSwitchTarget && Time.time - lastSwitchTime < 1f)
            {
                return false;
            }

            NodePanelBase[] nodes = FindObjectsOfType<NodePanelBase>(true);
            foreach (NodePanelBase node in nodes)
            {
                if (node == null || node.datas == null || node.datas.name != nodeName)
                {
                    continue;
                }

                if (!node.isActiveAndEnabled)
                {
                    // 非活动节点上切题会加载到隐藏面板，跳过。
                    continue;
                }

                if (node.activeChild != null && node.activeChild.datas != null
                    && node.activeChild.datas.name == topicName)
                {
                    return false; // 已经在目标题目上
                }

                lastSwitchTarget = key;
                lastSwitchTime = Time.time;
                try
                {
                    node.LoadChild(topicName);
                    BpfNetLog.Info(LogTag, "topic_switched",
                        "按 Host 状态切换题目：" + nodeName + "/" + topicName);
                }
                catch (System.Exception e)
                {
                    BpfNetLog.Warning(LogTag, "topic_switch_failed",
                        "切换到 " + key + " 失败：" + e.Message);
                }

                return true;
            }

            return false;
        }

        // ------------------------------------------------------------ 晚加入

        /// <summary>
        /// Client 侧：进入协作阶段后请求一次完整快照。收到题目状态后停止重试，
        /// 最多重试 5 次，避免 Host 侧没有活动面板时无限打点。
        /// </summary>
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
                using (FastBufferWriter writer = new FastBufferWriter(16, Allocator.Temp))
                {
                    writer.WriteValueSafe(manager.LocalClientId);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.SessionSnapshotRequest, writer,
                        NetworkDelivery.Reliable);
                }

                BpfNetLog.Info(LogTag, "snapshot_requested",
                    "已请求会话快照（第 " + snapshotRequestCount + " 次）");
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_request_failed", e.Message);
            }
        }

        /// <summary>Host 收到晚加入快照请求：补对象表、抓取物状态，并立刻广播一次题目状态。</summary>
        public static void HandleSnapshotRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong reportedClientId);

            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            if (reportedClientId != senderClientId)
            {
                BpfNetLog.Warning(LogTag, "snapshot_identity_mismatch",
                    "快照请求自报 clientId=" + reportedClientId + "，实际发送者=" + senderClientId);
            }

            if (Instance != null)
            {
                Instance.SendSnapshotTo(senderClientId);
                Instance.SendTopicStateToAll();
            }

            // 顺序要求：先补货架动态副本（创建并登记实例 ID），再补抓取物位姿/占用，
            // 否则交互快照会按 id 找不到对象而静默丢弃状态。
            BpfRackAssemblyNetwork.SendSnapshotTo(senderClientId);
            BpfInteractiveRegistry.SendSnapshotTo(senderClientId);

            BpfNetLog.Info(LogTag, "snapshot_served",
                "已响应用户端 clientId=" + senderClientId + " 的快照请求");
        }

        /// <summary>Host 在有新客户端加入时调用：把对象占用表补给它。</summary>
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

                BpfNetLog.Info(LogTag, "snapshot_sent",
                    "已向 clientId=" + clientId + " 发送对象快照（" + snapshot.Count + " 条）");
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_failed", e.Message);
            }
        }

        /// <summary>Client 收到对象快照。</summary>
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

        // ------------------------------------------------------------ 工具

        private static GameObject FindObjectByName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            GameObject[] all = Object.FindObjectsOfType<GameObject>(true);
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
