using System;
using Unity.Collections;
using Unity.Netcode;

namespace Bpf.Networking
{
    /// <summary>
    /// NGO 命名消息（CustomMessagingManager）集中定义。
    ///
    /// 消息名一旦上线不要改名：旧版本 APK 与新版本混用时靠名字路由。
    /// 载荷一律用 FastBufferWriter/Reader 的 WriteValueSafe/ReadValueSafe，
    /// 读写顺序必须逐字段对齐，两端任何一侧字段增删都视为协议变更
    /// （需要同步提升 protocolVersion）。
    /// </summary>
    public static class BpfNetMessage
    {
        // ---- 已在阶段 0 之后启用的消息（提前占位，避免后期改名） ----

        /// <summary>玩家姿态广播（不可靠传输，Client -> 所有人，Host 权威转发略）。</summary>
        public const string PlayerPose = "bpf/player_pose";

        /// <summary>晚加入者请求完整会话快照（Client -> Host）。</summary>
        public const string SessionSnapshotRequest = "bpf/session_snapshot_request";

        /// <summary>Host 下发会话快照（Host -> 请求方）。</summary>
        public const string SessionSnapshot = "bpf/session_snapshot";

        /// <summary>Host 主动通知"房主已离开"（Host -> 所有人）。</summary>
        public const string HostLeft = "bpf/host_left";

        /// <summary>业务点击请求（Client -> Host）与结果广播（Host -> 所有人）。</summary>
        public const string BusinessClick = "bpf/business_click";
        public const string BusinessResult = "bpf/business_result";

        /// <summary>交互物体抓取/释放请求（Client -> Host）与占用变更广播。</summary>
        public const string InteractiveRequest = "bpf/interactive_request";
        public const string InteractiveResult = "bpf/interactive_result";

        /// <summary>抓取物位姿流（拥有者 -> Host -> 全员，低频不可靠传输）。</summary>
        public const string InteractivePose = "bpf/interactive_pose";

        /// <summary>晚加入时 Host 下发的抓取物位姿补齐（一次性，可靠传输）。</summary>
        public const string InteractiveSnapshot = "bpf/interactive_snapshot";

        /// <summary>校准点上报（每端 -> Host）与校准完成广播（Host -> 所有人）。</summary>
        public const string CalibrationReport = "bpf/calibration_report";
        public const string CalibrationComplete = "bpf/calibration_complete";

        /// <summary>音视频事件同步广播（Host -> 所有人，携带网络起始时间）。</summary>
        public const string AvEvent = "bpf/av_event";

        /// <summary>协议 v6：Client 音视频操作请求（Client -> Host，Host 执行并广播 AvEvent）。</summary>
        public const string AvActionRequest = "bpf/av_action_request";

        /// <summary>
        /// 阶段 3 业务桥接消息：
        ///   InteractionRequest  Client -> Host：业务点击/交互占用请求（Host 裁决执行）；
        ///   TopicState          Host -> 全员：题目面板状态镜像（0.5s 周期）；
        ///   ObjectSnapshot      Host -> 晚加入 Client：对象占用表一次性补齐。
        /// </summary>
        public const string InteractionRequest = "bpf/interaction_request";
        public const string TopicState = "bpf/topic_state";
        public const string ObjectSnapshot = "bpf/object_snapshot";

        /// <summary>货架装配召唤请求（Client -> Host）。</summary>
        public const string RackSpawnRequest = "bpf/rack_spawn_request";
        /// <summary>Host 权威货架实例生成/晚加入快照（Host -> Client）。</summary>
        public const string RackSpawn = "bpf/rack_spawn";
        public const string RackSnapshot = "bpf/rack_snapshot";
        /// <summary>召唤请求结果（Host -> 请求 Client）。</summary>
        public const string RackSpawnResult = "bpf/rack_spawn_result";
        /// <summary>Host 权威销毁货架动态实例（Host -> Client）。</summary>
        public const string RackDespawn = "bpf/rack_despawn";
        /// <summary>货架部件放置请求（Client -> Host）。</summary>
        public const string RackPlacementRequest = "bpf/rack_placement_request";
        /// <summary>Host 权威放置结果（Host -> Client）。</summary>
        public const string RackPlacementResult = "bpf/rack_placement_result";

        /// <summary>
        /// 协议 v5 模块专用协作状态（Host -> 全员 / 晚加入快照分片）。
        /// 与 TopicState 配合使用：TopicState 负责面板级状态，本消息负责节点/模块
        /// 专用子状态（绘制、贴码、螺丝、配网检查点、工作流等）。
        /// </summary>
        public const string CollaborationState = "bpf/collab_state";

        /// <summary>协议 v6：离散权威状态提交点（Host -> Client，可靠）。</summary>
        public const string StateCommit = "bpf/state_commit";
        /// <summary>协议 v6：客户端已应用版本确认（Client -> Host，可靠）。</summary>
        public const string StateAck = "bpf/state_ack";
        /// <summary>协议 v6：轻量状态心跳（Host -> Client，不可靠，5Hz）。</summary>
        public const string SyncHeartbeat = "bpf/sync_heartbeat";
        /// <summary>协议 v6：完整快照事务清单（Host -> Client，可靠）。</summary>
        public const string SnapshotManifest = "bpf/snapshot_manifest";
        /// <summary>协议 v6：纯视觉连续预览（如 M05 墨斗线，Host 转发，不可靠）。</summary>
        public const string ContinuousPreview = "bpf/continuous_preview";
        /// <summary>Host 权威的场景物体镜像（节点根与步骤物体的可见度 + 本地 transform）。</summary>
        public const string SceneMirror = "bpf/scene_mirror";
    }

    public static class BpfSnapshotSections
    {
        public const int Topic = 1;
        public const int Modules = 2;
        public const int Racks = 4;
        public const int Objects = 8;
        public const int Interactive = 16;
        public const int All = Topic | Modules | Racks | Objects | Interactive;
    }

    public static class BpfInteractivePoseFlags
    {
        public const byte None = 0;
        public const byte Held = 1;
        public const byte Final = 2;
        public const byte Locked = 4;
        public const byte HostOrigin = 8;
    }

    public static class BpfSnapshotRequestReason
    {
        public const byte Initial = 0;
        public const byte Desync = 1;
        public const byte HashMismatch = 2;
        public const byte SnapshotTimeout = 3;
        public const byte SceneReady = 4;
        public const byte ApplyFailed = 5;
    }

    public struct BpfRackSpawnRequestPayload : INetworkSerializable
    {
        public ulong requestId;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes topicName;
        public FixedString64Bytes itemKey;
        public int stepIndex;
        public bool tool;

        // 协议 v5：统一请求序号/权威版本与动作键。
        public uint requestSeq;
        public int expectedStateVersion;
        public FixedString64Bytes actionKey;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref requestId);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref itemKey);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref tool);
            serializer.SerializeValue(ref requestSeq);
            serializer.SerializeValue(ref expectedStateVersion);
            serializer.SerializeValue(ref actionKey);
        }
    }

    /// <summary>
    /// Host 权威动态实例描述；位置和旋转都在三点校准后的会话空间中。
    /// 同一载荷用于实时生成广播和晚加入快照。
    /// </summary>
    public struct BpfRackAssemblyEntityPayload : INetworkSerializable
    {
        public ulong runtimeInstanceId;
        public FixedString64Bytes sceneName;
        public FixedString64Bytes objectName;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes topicName;
        public FixedString64Bytes itemKey;
        public int stepIndex;
        public bool tool;
        public float posX, posY, posZ;
        public float rotX, rotY, rotZ, rotW;
        public bool held;
        public ulong ownerClientId;

        // 协议 v6：跨会话与状态版本排序。
        public int epoch;
        public int stateVersion;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref runtimeInstanceId);
            serializer.SerializeValue(ref sceneName);
            serializer.SerializeValue(ref objectName);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref itemKey);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref tool);
            serializer.SerializeValue(ref posX);
            serializer.SerializeValue(ref posY);
            serializer.SerializeValue(ref posZ);
            serializer.SerializeValue(ref rotX);
            serializer.SerializeValue(ref rotY);
            serializer.SerializeValue(ref rotZ);
            serializer.SerializeValue(ref rotW);
            serializer.SerializeValue(ref held);
            serializer.SerializeValue(ref ownerClientId);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
        }
    }

    public struct BpfRackSpawnResultPayload : INetworkSerializable
    {
        public ulong requestId;
        public bool accepted;
        public FixedString128Bytes reason;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref requestId);
            serializer.SerializeValue(ref accepted);
            serializer.SerializeValue(ref reason);
        }
    }

    public struct BpfRackDespawnPayload : INetworkSerializable
    {
        public ulong runtimeInstanceId;
        public int epoch;
        public int stateVersion;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref runtimeInstanceId);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
        }
    }

    public struct BpfRackPlacementRequestPayload : INetworkSerializable
    {
        public ulong runtimeInstanceId;
        public BpfObjectId id;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes topicName;
        public int stepIndex;

        // 协议 v5：统一请求序号/权威版本与动作键。
        public uint requestSeq;
        public int expectedStateVersion;
        public FixedString64Bytes actionKey;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref runtimeInstanceId);
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref requestSeq);
            serializer.SerializeValue(ref expectedStateVersion);
            serializer.SerializeValue(ref actionKey);
        }
    }

    public struct BpfRackPlacementResultPayload : INetworkSerializable
    {
        public ulong runtimeInstanceId;
        public BpfObjectId id;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes topicName;
        public int stepIndex;
        public int targetIndex;
        public bool stepCompleted;
        public bool accepted;

        // 协议 v6：用于丢弃快照暂存期间的陈旧放置结果。
        public int epoch;
        public int stateVersion;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref runtimeInstanceId);
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref targetIndex);
            serializer.SerializeValue(ref stepCompleted);
            serializer.SerializeValue(ref accepted);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
        }
    }

    /// <summary>
    /// 玩家姿态载荷：头 + 双手的位置/旋转，25Hz 不可靠传输。
    /// 阶段 1 发送本机原始姿态；阶段 2 接入三点校准后，
    /// 发送前会经过 LocalPoseToSession 归一化到会话空间。
    /// </summary>
    public struct BpfPosePayload : INetworkSerializable
    {
        public ulong clientId;
        public float headPosX, headPosY, headPosZ;
        public float headRotX, headRotY, headRotZ, headRotW;
        public float leftPosX, leftPosY, leftPosZ;
        public float leftRotX, leftRotY, leftRotZ, leftRotW;
        public float rightPosX, rightPosY, rightPosZ;
        public float rightRotX, rightRotY, rightRotZ, rightRotW;
        public bool hasLeft;
        public bool hasRight;

        // NGO 1.5.2 的 INetworkSerializable 是泛型签名（BufferSerializer<T>），
        // 不是 NetworkSerializer——写错会报 CS0535 + CS0246。
        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref headPosX);
            serializer.SerializeValue(ref headPosY);
            serializer.SerializeValue(ref headPosZ);
            serializer.SerializeValue(ref headRotX);
            serializer.SerializeValue(ref headRotY);
            serializer.SerializeValue(ref headRotZ);
            serializer.SerializeValue(ref headRotW);
            serializer.SerializeValue(ref leftPosX);
            serializer.SerializeValue(ref leftPosY);
            serializer.SerializeValue(ref leftPosZ);
            serializer.SerializeValue(ref leftRotX);
            serializer.SerializeValue(ref leftRotY);
            serializer.SerializeValue(ref leftRotZ);
            serializer.SerializeValue(ref leftRotW);
            serializer.SerializeValue(ref rightPosX);
            serializer.SerializeValue(ref rightPosY);
            serializer.SerializeValue(ref rightPosZ);
            serializer.SerializeValue(ref rightRotX);
            serializer.SerializeValue(ref rightRotY);
            serializer.SerializeValue(ref rightRotZ);
            serializer.SerializeValue(ref rightRotW);
            serializer.SerializeValue(ref hasLeft);
            serializer.SerializeValue(ref hasRight);
        }
    }

    /// <summary>
    /// 校准点上报（各端 → Host）：本机空间下三个物理标记点的坐标。
    /// 一次上报三个点，避免多包乱序；Host 收集齐后再统一解算。
    /// </summary>
    public struct BpfCalibrationReportPayload : INetworkSerializable
    {
        public ulong clientId;
        public float p0x, p0y, p0z;
        public float p1x, p1y, p1z;
        public float p2x, p2y, p2z;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref p0x);
            serializer.SerializeValue(ref p0y);
            serializer.SerializeValue(ref p0z);
            serializer.SerializeValue(ref p1x);
            serializer.SerializeValue(ref p1y);
            serializer.SerializeValue(ref p1z);
            serializer.SerializeValue(ref p2x);
            serializer.SerializeValue(ref p2y);
            serializer.SerializeValue(ref p2z);
        }
    }

    /// <summary>
    /// 校准完成广播（Host → 全员）：某个客户端的「本机空间 → 会话空间」变换。
    /// 每个客户端一条消息，接收端只认自己那条。
    /// </summary>
    public struct BpfCalibrationResultPayload : INetworkSerializable
    {
        public ulong clientId;
        public float posX, posY, posZ;
        public float rotX, rotY, rotZ, rotW;
        public bool valid;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref posX);
            serializer.SerializeValue(ref posY);
            serializer.SerializeValue(ref posZ);
            serializer.SerializeValue(ref rotX);
            serializer.SerializeValue(ref rotY);
            serializer.SerializeValue(ref rotZ);
            serializer.SerializeValue(ref rotW);
            serializer.SerializeValue(ref valid);
        }
    }

    /// <summary>
    /// 交互请求（Client → Host）：Client 只发请求，是否执行由 Host 裁决。
    ///
    /// 协议 v2 起补充题目上下文：Host 不再信任 clientId，也不再用全局同名查找，
    /// 而是按 nodeName + topicName + stepIndex 定位「请求方当前所在的题目」，
    /// 再在该题目子树内按 targetName / targetPath 找目标对象。
    /// </summary>
    public struct BpfInteractionRequestPayload : INetworkSerializable
    {
        /// <summary>仅用于日志；权威来源是 NGO 提供的 senderClientId。</summary>
        public ulong clientId;
        public BpfObjectId id;

        /// <summary>请求方当前节点名（NodePanelBase.datas.name）。</summary>
        public FixedString64Bytes nodeName;

        /// <summary>请求方当前题目名（PanelTopicBase.datas.name）。</summary>
        public FixedString64Bytes topicName;

        /// <summary>请求方发起时的步骤序号，用于拒绝旧题目的延迟请求。</summary>
        public int stepIndex;

        /// <summary>
        /// 目标的层级路径（从场景根逐段拼接）。仅作为同名冲突时的消歧依据，
        /// 解析失败时回退到「活动题目子树内按名字查找」。
        /// </summary>
        public FixedString512Bytes targetPath;

        // ---- 协议 v5 协作字段 ----
        /// <summary>每端每会话从 1 单调递增；Host 按发送者去重与拒绝过期包。</summary>
        public uint requestSeq;

        /// <summary>发起时本端已知的权威状态版本（全局流程操作要求精确匹配）。</summary>
        public int expectedStateVersion;

        /// <summary>BpfOperationKind 的字节值。</summary>
        public byte operation;

        /// <summary>动作键（如模块 Key、按钮/步骤名、检查点等）。</summary>
        public FixedString64Bytes actionKey;

        /// <summary>表单键值对 / 文本输入值。</summary>
        public FixedString512Bytes inputData;

        /// <summary>专用步骤操作参数或候选几何（JSON/键值文本，逻辑上限 2048 字节）。</summary>
        public FixedString4096Bytes specialState;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref targetPath);
            serializer.SerializeValue(ref requestSeq);
            serializer.SerializeValue(ref expectedStateVersion);
            serializer.SerializeValue(ref operation);
            serializer.SerializeValue(ref actionKey);
            serializer.SerializeValue(ref inputData);
            serializer.SerializeValue(ref specialState);
        }
    }

    /// <summary>
    /// 题目面板状态镜像（Host → 全员，0.5s 一次）：stepIndex / haveScore /
    /// errorNum / isSubmit + 节点名、题目名 + 已选答案。epoch 用于丢弃乱序的旧包。
    ///
    /// 协议 v2 起补充 nodeName 与 selection：晚加入的 Client 能据此切到正确题目，
    /// 选择题也能据此恢复选项选中视觉，而不是只同步几个数字字段。
    /// </summary>
    public struct BpfTopicStatePayload : INetworkSerializable
    {
        public int epoch;
        public int stepIndex;
        public int haveScore;
        public int errorNum;
        public bool isSubmit;
        public FixedString64Bytes topicName;
        public FixedString64Bytes nodeName;

        /// <summary>已选答案 / 已完成步骤，用 '|' 连接。空串表示没有选择。</summary>
        public FixedString512Bytes selection;

        // ---- 协议 v5 字段 ----
        /// <summary>Host 权威状态版本；0 表示兼容旧发送方（仅测试/迁移）。</summary>
        public int stateVersion;

        /// <summary>是否为晚加入/重连完整快照中的题目状态。</summary>
        public bool isSnapshot;

        /// <summary>表单字段键值对（JSON 对象字符串，值一律为字符串）。</summary>
        public FixedString512Bytes formValues;

        /// <summary>当前模块/题目的专用状态（JSON 对象字符串）。</summary>
        public FixedString4096Bytes specialState;

        // ---- 协议 v6 字段 ----
        public int sessionEpoch;
        public FixedString64Bytes snapshotId;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stepIndex);
            serializer.SerializeValue(ref haveScore);
            serializer.SerializeValue(ref errorNum);
            serializer.SerializeValue(ref isSubmit);
            serializer.SerializeValue(ref topicName);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref selection);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref isSnapshot);
            serializer.SerializeValue(ref formValues);
            serializer.SerializeValue(ref specialState);
            serializer.SerializeValue(ref sessionEpoch);
            serializer.SerializeValue(ref snapshotId);
        }
    }

    /// <summary>
    /// 协议 v5：统一操作结果（Host -> 请求方）。失败时 reason 给用户/诊断原因，
    /// 成功且需要携带模块结果时 authoritativeState 为权威状态摘要。
    /// </summary>
    public struct BpfBusinessResultPayload : INetworkSerializable
    {
        public uint requestSeq;
        public byte operation;
        public bool accepted;
        public int stateVersion;
        public FixedString128Bytes reason;
        public FixedString4096Bytes authoritativeState;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref requestSeq);
            serializer.SerializeValue(ref operation);
            serializer.SerializeValue(ref accepted);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref reason);
            serializer.SerializeValue(ref authoritativeState);
        }
    }

    /// <summary>
    /// 协议 v5：模块专用协作状态（Host -> 全员 / 晚加入快照分片）。
    /// stateJson 以 4KB 为上限分片；同一 snapshotId 的连续 index 收齐后才应用。
    /// </summary>
    public struct BpfCollaborationStatePayload : INetworkSerializable
    {
        public int stateVersion;
        public FixedString64Bytes snapshotId;
        public int snapshotIndex;
        public int snapshotCount;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes moduleKey;
        public FixedString4096Bytes stateJson;
        public bool isSnapshotPart;

        // 协议 v6：所属会话纪元。
        public int sessionEpoch;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref snapshotId);
            serializer.SerializeValue(ref snapshotIndex);
            serializer.SerializeValue(ref snapshotCount);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref moduleKey);
            serializer.SerializeValue(ref stateJson);
            serializer.SerializeValue(ref isSnapshotPart);
            serializer.SerializeValue(ref sessionEpoch);
        }
    }

    /// <summary>
    /// 对象状态快照（Host → 新加入的 Client）：一次性把已占用的业务对象补齐。
    /// </summary>
    public struct BpfObjectSnapshotPayload : INetworkSerializable
    {
        public int count;
        public int epoch;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref count);
            serializer.SerializeValue(ref epoch);
        }
    }

    /// <summary>
    /// 抓取/释放请求（Client -> Host）。Host 自己抓着时本地直接仲裁，不走消息。
    /// </summary>
    public struct BpfInteractiveRequestPayload : INetworkSerializable
    {
        public ulong clientId;
        public BpfObjectId id;
        public bool grab; // true=抓取 false=释放

        // 协议 v5：统一请求序号/权威版本与动作键。
        public uint requestSeq;
        public int expectedStateVersion;
        public FixedString64Bytes actionKey;

        // 协议 v6：Release 携带最终位姿，Host 应用后再释放占用。
        public uint poseSeq;
        public float finalPosX, finalPosY, finalPosZ;
        public float finalRotX, finalRotY, finalRotZ, finalRotW;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref grab);
            serializer.SerializeValue(ref requestSeq);
            serializer.SerializeValue(ref expectedStateVersion);
            serializer.SerializeValue(ref actionKey);
            serializer.SerializeValue(ref poseSeq);
            serializer.SerializeValue(ref finalPosX);
            serializer.SerializeValue(ref finalPosY);
            serializer.SerializeValue(ref finalPosZ);
            serializer.SerializeValue(ref finalRotX);
            serializer.SerializeValue(ref finalRotY);
            serializer.SerializeValue(ref finalRotZ);
            serializer.SerializeValue(ref finalRotW);
        }
    }

    /// <summary>
    /// 占用变更广播（Host -> 全员）：granted=请求是否批准，
    /// held=当前是否被占用，ownerClientId=占用者（held=false 时为 0）。
    /// </summary>
    public struct BpfInteractiveResultPayload : INetworkSerializable
    {
        public BpfObjectId id;
        public bool granted;
        public bool held;
        public ulong ownerClientId;

        // 协议 v6：占用结果排序与锁定。
        public int epoch;
        public int stateVersion;
        public uint claimSeq;
        public bool locked;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref granted);
            serializer.SerializeValue(ref held);
            serializer.SerializeValue(ref ownerClientId);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref claimSeq);
            serializer.SerializeValue(ref locked);
        }
    }

    /// <summary>
    /// 抓取物位姿流（拥有者 -> Host -> 全员）：低频权威写入。
    /// held=false 的最后一帧是释放落点，接收端硬对齐。
    /// </summary>
    public struct BpfInteractivePosePayload : INetworkSerializable
    {
        public BpfObjectId id;
        public float posX, posY, posZ;
        public float rotX, rotY, rotZ, rotW;
        public ulong ownerClientId;
        public bool held;

        // 协议 v6：每物体权威序号与最终/锁定标记。
        public int epoch;
        public uint seq;
        public byte flags;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref posX);
            serializer.SerializeValue(ref posY);
            serializer.SerializeValue(ref posZ);
            serializer.SerializeValue(ref rotX);
            serializer.SerializeValue(ref rotY);
            serializer.SerializeValue(ref rotZ);
            serializer.SerializeValue(ref rotW);
            serializer.SerializeValue(ref ownerClientId);
            serializer.SerializeValue(ref held);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref seq);
            serializer.SerializeValue(ref flags);
        }
    }

    /// <summary>
    /// 晚加入补齐用的一条抓取物状态（Host -> 新 Client）。
    /// </summary>
    public struct BpfInteractiveSnapshotItem : INetworkSerializable
    {
        public BpfObjectId id;
        public float posX, posY, posZ;
        public float rotX, rotY, rotZ, rotW;
        public bool held;
        public ulong ownerClientId;

        // 协议 v6：快照中的权威序号与锁定标记。
        public uint seq;
        public byte flags;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref posX);
            serializer.SerializeValue(ref posY);
            serializer.SerializeValue(ref posZ);
            serializer.SerializeValue(ref rotX);
            serializer.SerializeValue(ref rotY);
            serializer.SerializeValue(ref rotZ);
            serializer.SerializeValue(ref rotW);
            serializer.SerializeValue(ref held);
            serializer.SerializeValue(ref ownerClientId);
            serializer.SerializeValue(ref seq);
            serializer.SerializeValue(ref flags);
        }
    }

    public struct BpfStateCommitPayload : INetworkSerializable
    {
        public int epoch;
        public int stateVersion;
        public ulong stateHash;
        public bool isSnapshot;
        public FixedString64Bytes snapshotId;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref stateHash);
            serializer.SerializeValue(ref isSnapshot);
            serializer.SerializeValue(ref snapshotId);
        }
    }

    public struct BpfStateAckPayload : INetworkSerializable
    {
        public ulong clientId;
        public int epoch;
        public int appliedStateVersion;
        public ulong stateHash;
        public bool snapshotReady;
        public FixedString64Bytes nodeName;
        public FixedString64Bytes topicName;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref appliedStateVersion);
            serializer.SerializeValue(ref stateHash);
            serializer.SerializeValue(ref snapshotReady);
            serializer.SerializeValue(ref nodeName);
            serializer.SerializeValue(ref topicName);
        }
    }

    public struct BpfSyncHeartbeatPayload : INetworkSerializable
    {
        public int epoch;
        public int stateVersion;
        public ulong stateHash;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref stateHash);
        }
    }

    public struct BpfSnapshotManifestPayload : INetworkSerializable
    {
        public int epoch;
        public int stateVersion;
        public ulong stateHash;
        public FixedString64Bytes snapshotId;
        public int sectionMask;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref stateVersion);
            serializer.SerializeValue(ref stateHash);
            serializer.SerializeValue(ref snapshotId);
            serializer.SerializeValue(ref sectionMask);
        }
    }

    public struct BpfSnapshotRequestPayload : INetworkSerializable
    {
        public int epoch;
        public int appliedStateVersion;
        public ulong stateHash;
        public bool isReconnect;
        public byte reason;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref appliedStateVersion);
            serializer.SerializeValue(ref stateHash);
            serializer.SerializeValue(ref isReconnect);
            serializer.SerializeValue(ref reason);
        }
    }

    public struct BpfContinuousPreviewPayload : INetworkSerializable
    {
        public int epoch;
        public uint seq;
        public FixedString64Bytes channel;
        public BpfObjectId handleId;
        public bool active;
        public FixedString512Bytes stateJson;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref epoch);
            serializer.SerializeValue(ref seq);
            serializer.SerializeValue(ref channel);
            serializer.SerializeValue(ref handleId);
            serializer.SerializeValue(ref active);
            serializer.SerializeValue(ref stateJson);
        }
    }

    /// <summary>
    /// 音视频事件载荷：事件 ID + 网络起始时间 + 状态 + 类别 + 资产名。
    /// 接收端按 `startServerTime - ServerTime` 计算本地起播时刻，
    /// 到点在本地执行播放，双端误差由 leadTime（默认 150ms）吸收。
    ///
    /// kind: 0=audio(PlayAudio) 1=bgm 2=stepvoice 3=stepvoicestop
    ///       4=video 5=videopause 6=videoresume 7=videostop
    /// state: 0=play 1=pause 2=stop 3=seek
    /// argument: 步骤语音时=stepIndex（本地按索引解析自己的 clip）；其余 0
    /// </summary>
    public struct BpfAvEventPayload : INetworkSerializable
    {
        public int eventId;
        public double startServerTime;
        public byte state;
        public byte kind;
        public double argument;
        public FixedString64Bytes assetName;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref eventId);
            serializer.SerializeValue(ref startServerTime);
            serializer.SerializeValue(ref state);
            serializer.SerializeValue(ref kind);
            serializer.SerializeValue(ref argument);
            serializer.SerializeValue(ref assetName);
        }
    }

    /// <summary>Client 音视频操作请求（Client -> Host）。kind 编码与 BpfAvEventPayload 一致。</summary>
    public struct BpfAvActionRequestPayload : INetworkSerializable
    {
        public ulong clientId;
        public byte kind;
        public byte state;
        public double argument;
        public FixedString64Bytes assetName;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref kind);
            serializer.SerializeValue(ref state);
            serializer.SerializeValue(ref argument);
            serializer.SerializeValue(ref assetName);
        }
    }
}
