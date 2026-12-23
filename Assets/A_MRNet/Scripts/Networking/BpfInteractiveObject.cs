using MixedReality.Toolkit.SpatialManipulation;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;

namespace Bpf.Networking
{
    /// <summary>
    /// 可抓取业务物体（阶段 4：抓取平滑）。
    ///
    /// 挂接方式：运行期由 <see cref="BpfInteractiveRegistry.ScanActiveScene"/>
    /// 给场景里带 ObjectManipulator（MRTK3，基于 XRI）的物体自动挂载；
    /// 业务脚本也可以手动 AddComponent。场景文件零改动。
    ///
    /// 权威模型（Host 仲裁占用 + 拥有者流式位姿）：
    ///   1. 抓取/释放先过 Host 仲裁（复用 <see cref="BpfObjectStateRegistry"/>
    ///      占用表——与业务点击同一张表，同一物体同一时刻只允许一个操作者）；
    ///   2. 占用成立后由「拥有者」以低频（默认 10Hz）把位姿发往 Host，
    ///      Host 再广播全员（NGO 纯客户端不能直接群发，见 BpfNetSend）；
    ///   3. 非拥有者把位姿喂进双快照插值缓冲，每帧连续跟随，无跳变；
    ///   4. 位姿一律先归一化到会话空间（三点校准），双设备坐标才一致；
    ///   5. 释放时拥有者补发一帧 held=false 的可靠位姿做落点硬对齐。
    ///
    /// 本地输入：自动挂 ObjectManipulator 的 firstSelectEntered /
    /// lastSelectExited；无 MRTK 环境（验证台/单测）可直接调用公开的
    /// <see cref="BeginLocalGrab"/> / <see cref="EndLocalRelease"/>。
    ///
    /// 已知限制（与旧框架一致，阶段 5 双机复测后处理）：
    ///   - Client 抓取被 Host 拒绝时，本机 MRTK 已经抓起物体：现在会先取消本地
    ///     选择（XRInteractionManager.CancelInteractableSelection）再回到抓取前位姿，
    ///     不再停在半空与 Host 状态分裂；
    ///   - 未校准（非 Playing）阶段拒绝抓取，语义与业务点击相同。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfInteractiveObject : MonoBehaviour
    {
        private const string LogTag = "Bpf|Interactive";

        [Tooltip("旧版位姿流频率兼容字段；运行时统一读取 BpfLanNetworkSettings.EffectiveContinuousHz。")]
        [SerializeField] private float sendHz = 25f;

        [Tooltip("插值窗口（秒）：接收端按此刻前的历史位姿渲染，默认 2 / 连续同步频率。")]
        [SerializeField] private float interpolationWindow = 0.08f;

        private ObjectManipulator manipulator;
        private BpfGrabGate grabGate;
        private BpfObjectId id;
        private bool registered;

        // 本地是否为当前拥有者（Host 仲裁通过后才置位）
        private bool localHeld;
        private bool pendingGrab;
        private uint ownerSeq;
        private bool remoteLocked;

        // 网络占用门控：其他客户端持有时只更新这一个门控，
        // 不直接覆盖步骤脚本对 manipulator.enabled 的决定。
        private bool networkBlocked;

        // 抓取前位姿：Host 拒绝时用来回弹
        private bool grabPoseCaptured;
        private Vector3 grabStartPosition;
        private Quaternion grabStartRotation;

        // 拥有者发送节流
        private float sendInterval;
        private float sendTimer;

        // 接收端双快照插值缓冲（会话空间已转本机空间）
        private bool hasPrevious;
        private Vector3 previousPosition;
        private Quaternion previousRotation;
        private Vector3 latestPosition;
        private Quaternion latestRotation;
        private float previousReceiveTime;
        private float latestReceiveTime;

        public BpfObjectId Id => id;
        public BpfObjectId ObjectId => id;

        /// <summary>本机是否为该物体的当前拥有者。</summary>
        public bool LocalHeld => localHeld;
        public bool PendingGrab => pendingGrab;
        public uint OwnerSeq => ownerSeq;

        /// <summary>诊断用：本会话已发送的位姿流帧数（含落点帧）。</summary>
        public static int PoseFramesSent { get; private set; }

        /// <summary>诊断/调参用：插值窗口（秒）。自测可临时改大以绕过编辑器低帧率。</summary>
        public float InterpolationWindow
        {
            get => interpolationWindow;
            set => interpolationWindow = Mathf.Max(0.01f, value);
        }

        private void Awake()
        {
            manipulator = GetComponent<ObjectManipulator>();
            grabGate = BpfGrabGate.For(manipulator);
            // 统一走 ID 工厂：同名可抓取物由场景表补上层级路径，其余仍是 scene+name。
            id = BpfObjectIds.For(transform);
        }

        private void OnEnable()
        {
            BpfInteractiveRegistry.Register(this);
            registered = true;
            HookManipulator(true);
            if (grabGate != null)
            {
                grabGate.SetGate(this, !networkBlocked);
            }
        }

        private void OnDisable()
        {
            HookManipulator(false);
            if (grabGate != null)
            {
                grabGate.ClearGate(this);
            }
            // 不随 OnDisable 注销：节点/步骤激活顺序不同会导致两端注册集合不一致，
            // 快照也会因本地缺少对象而失败。仅在 OnDestroy 真正销毁时注销。
        }

        private void OnDestroy()
        {
            if (grabGate != null)
            {
                grabGate.ClearGate(this);
            }
            if (registered)
            {
                BpfInteractiveRegistry.Unregister(this);
                registered = false;
            }
            BpfObjectIds.UnregisterRuntimeId(transform);
            if (id.runtimeInstanceId != 0)
            {
                BpfObjectStateRegistry.Remove(id);
            }
        }

        private void Update()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.NetworkManager == null || !boot.NetworkManager.IsListening)
            {
                return;
            }

            if (localHeld)
            {
                if (!boot.NetworkManager.IsServer)
                {
                    UpdateOwnerStream();
                }
                return;
            }

            UpdateRemoteInterpolation();
        }

        // ------------------------------------------------------------ 本地输入

        private void HookManipulator(bool hook)
        {
            if (!Application.isPlaying || manipulator == null)
            {
                return;
            }

            if (hook)
            {
                manipulator.firstSelectEntered.AddListener(HandleManipulatorGrabbed);
                manipulator.lastSelectExited.AddListener(HandleManipulatorReleased);
            }
            else
            {
                manipulator.firstSelectEntered.RemoveListener(HandleManipulatorGrabbed);
                manipulator.lastSelectExited.RemoveListener(HandleManipulatorReleased);
            }
        }

        private void HandleManipulatorGrabbed(SelectEnterEventArgs args)
        {
            BeginLocalGrab();
        }

        private void HandleManipulatorReleased(SelectExitEventArgs args)
        {
            EndLocalRelease();
        }

        /// <summary>
        /// 本地用户发起抓取（MRTK 选择事件或验证台手动调用）。
        /// 返回 true = 请求已被网络层受理（Host 本地获批 / Client 已上报）。
        /// </summary>
        public bool BeginLocalGrab()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.RoomService == null || !boot.RoomService.IsInRoom)
            {
                return false; // 单机：不拦，抓取完全走本地
            }

            NetworkManager manager = boot.NetworkManager;
            if (manager == null || !manager.IsListening)
            {
                return false;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "grab_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，抓取暂不可用（需先完成校准）");
                return false;
            }

            // 记录抓取前位姿：Client 被 Host 拒绝时用它回弹。
            grabStartPosition = transform.position;
            grabStartRotation = transform.rotation;
            grabPoseCaptured = true;

            if (manager.IsServer)
            {
                BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
                if (runtime == null || !runtime.TryGrabHostLocal(id))
                {
                    BpfNetLog.Warning(LogTag, "grab_rejected", "Host 本地仲裁拒绝：" + id);
                    RestoreLocalGrab();
                    return false;
                }

                localHeld = true;
                pendingGrab = false;
                networkBlocked = false;
                grabPoseCaptured = false;
                ClearInterpolationBuffer();
                ApplyManipulatorOwnership();
                BpfNetLog.Info(LogTag, "grab_executed", "Host 本地抓取：" + id);
                return true;
            }

            BpfCollaborationRuntime clientRuntime = BpfCollaborationRuntime.Instance;
            if (clientRuntime == null || !clientRuntime.ClientSnapshotReady ||
                !clientRuntime.ClientSyncHealthy)
            {
                RestoreLocalGrab();
                return false;
            }

            pendingGrab = true;
            BpfInteractiveRequestPayload payload = new BpfInteractiveRequestPayload
            {
                clientId = manager.LocalClientId,
                id = id,
                grab = true,
                requestSeq = clientRuntime.NextClientRequestSeq(),
                expectedStateVersion = clientRuntime.AppliedStateVersion,
                actionKey = BpfCollabText.To64("Grab"),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.InteractiveRequest, writer, BpfNetSend.ReliableState);
                }

                BpfNetLog.Info(LogTag, "grab_requested", "已上报抓取请求：" + id);
            }
            catch (System.Exception e)
            {
                pendingGrab = false;
                RestoreLocalGrab();
                BpfNetLog.Warning(LogTag, "grab_request_failed", e.Message);
                return false;
            }

            return true;
        }

        /// <summary>本地用户释放（MRTK 选择退出或手动调用）。</summary>
        public void EndLocalRelease()
        {
            if (!localHeld && !pendingGrab)
            {
                return;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;

            // 授权返回前用户已经松手：补发取消/释放，避免 Host 留下孤儿占用。
            if (!localHeld && pendingGrab)
            {
                pendingGrab = false;
                if (manager != null && manager.IsListening && !manager.IsServer && runtime != null)
                {
                    SendInteractiveRequest(manager, runtime, false, 0f, 0f, 0f, 0f, 0f, 0f, 1f);
                }

                GrabPoseCapturedSafeReset();
                ApplyManipulatorOwnership();
                return;
            }

            // 释放请求携带最后位姿，Host 应用后再释放并广播可靠最终帧。
            float[] finalPose = BuildSessionPose(transform.position, transform.rotation);
            uint poseSeq = ++ownerSeq;
            localHeld = false;
            pendingGrab = false;
            networkBlocked = false;
            ClearInterpolationBuffer();

            if (manager == null || !manager.IsListening)
            {
                ApplyManipulatorOwnership();
                return;
            }

            if (manager.IsServer)
            {
                if (runtime != null)
                {
                    runtime.ReleaseHostLocal(id);
                }

                ApplyManipulatorOwnership();
                BpfNetLog.Info(LogTag, "release_executed", "Host 本地释放：" + id);
                return;
            }

            if (runtime == null || !SendInteractiveRequest(manager, runtime, false,
                    finalPose[0], finalPose[1], finalPose[2], finalPose[3], finalPose[4],
                    finalPose[5], finalPose[6], poseSeq))
            {
                BpfNetLog.Warning(LogTag, "release_request_failed", "释放请求发送失败：" + id);
            }

            ApplyManipulatorOwnership();
        }

        private bool SendInteractiveRequest(NetworkManager manager, BpfCollaborationRuntime runtime,
            bool grab, float px, float py, float pz, float rx, float ry, float rz, float rw,
            uint poseSeq = 0)
        {
            BpfInteractiveRequestPayload payload = new BpfInteractiveRequestPayload
            {
                clientId = manager.LocalClientId,
                id = id,
                grab = grab,
                requestSeq = runtime.NextClientRequestSeq(),
                expectedStateVersion = runtime.AppliedStateVersion,
                actionKey = BpfCollabText.To64(grab ? "Release" : "Release"),
                poseSeq = poseSeq,
                finalPosX = px,
                finalPosY = py,
                finalPosZ = pz,
                finalRotX = rx,
                finalRotY = ry,
                finalRotZ = rz,
                finalRotW = rw,
            };
            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(manager, BpfNetMessage.InteractiveRequest, writer,
                        BpfNetSend.ReliableState);
                }

                return true;
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "interactive_request_failed", e.Message);
                return false;
            }
        }

        private static float[] BuildSessionPose(Vector3 localPos, Quaternion localRot)
        {
            BpfSessionTransform transform = BpfSessionCalibration.LocalTransform;
            Vector3 pos = transform.valid ? transform.ApplyToPosition(localPos) : localPos;
            Quaternion rot = transform.valid ? transform.ApplyToRotation(localRot) : localRot;
            return new[] { pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w };
        }

        private void GrabPoseCapturedSafeReset()
        {
            grabPoseCaptured = false;
            localHeld = false;
            networkBlocked = false;
            ClearInterpolationBuffer();
        }

        // ------------------------------------------------------------ 拥有者流

        /// <summary>
        /// 拥有者侧：以 sendHz 采样本机 Transform，归一化到会话空间后发出。
        /// Host 拥有者直接广播全员；Client 拥有者发给 Host 由其转发。
        /// </summary>
        private void UpdateOwnerStream()
        {
            float hz = sendHz;
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                hz = runtime.ContinuousStateHz;
            }

            sendInterval = 1f / Mathf.Max(1f, hz);
            sendTimer += Time.deltaTime;
            if (sendTimer < sendInterval)
            {
                return;
            }

            sendTimer = 0f;
            SendPoseFrame(false);
        }

        private void SendPoseFrame(bool reliable)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsListening || manager.IsServer)
            {
                return;
            }

            // 本机空间 → 会话空间（校准未完成按单位变换直发）
            BpfSessionTransform sessionTransform = BpfSessionCalibration.LocalTransform;
            Vector3 position = sessionTransform.valid
                ? sessionTransform.ApplyToPosition(transform.position)
                : transform.position;
            Quaternion rotation = sessionTransform.valid
                ? sessionTransform.ApplyToRotation(transform.rotation)
                : transform.rotation;

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            uint seq = ++ownerSeq;
            BpfInteractivePosePayload payload = new BpfInteractivePosePayload
            {
                id = id,
                posX = position.x,
                posY = position.y,
                posZ = position.z,
                rotX = rotation.x,
                rotY = rotation.y,
                rotZ = rotation.z,
                rotW = rotation.w,
                ownerClientId = manager.LocalClientId,
                held = true,
                epoch = runtime != null ? runtime.SessionEpoch : 0,
                seq = seq,
                flags = BpfInteractivePoseFlags.Held,
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    BpfNetSend.ToHostOrAll(
                        manager, BpfNetMessage.InteractivePose, writer, NetworkDelivery.Unreliable);
                }

                PoseFramesSent++;
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "pose_send_failed", e.Message);
            }
        }

        // ------------------------------------------------------------ 消息处理

        /// <summary>Host 收到抓取/释放请求：统一交给 BpfCollaborationRuntime 权威裁决。</summary>
        public static void HandleInteractiveRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfInteractiveRequestPayload payload);

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsServer)
            {
                return; // 只有 Host 裁决
            }

            if (payload.clientId != senderClientId)
            {
                BpfNetLog.Warning(LogTag, "request_identity_mismatch",
                    "抓取请求自报 clientId=" + payload.clientId
                    + "，实际发送者=" + senderClientId);
                return;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime == null)
            {
                BpfNetLog.Warning(LogTag, "runtime_missing", "缺少画面协作运行时，拒绝交互请求");
                return;
            }

            runtime.HandleHostInteractiveRequest(senderClientId, payload);
        }

        /// <summary>全员收到占用变更广播。</summary>
        public static void HandleInteractiveResult(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfInteractiveResultPayload payload);
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.HandleInteractiveResultPayload(payload);
                return;
            }

            BpfInteractiveRegistry.ApplyResult(
                payload.id, payload.granted, payload.held, payload.ownerClientId);
        }

        /// <summary>
        /// 位姿流接收。Host 收到 Client 拥有者的流后负责转发全员
        /// （NGO 纯客户端不能群发）；拥有者本机跳过自己的回声。
        /// </summary>
        public static void HandleInteractivePose(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfInteractivePosePayload payload);
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.HandleInteractivePoseMessage(senderClientId, payload);
            }
        }

        // ------------------------------------------------------------ 状态应用

        /// <summary>应用 Host 的占用变更广播（兼容入口，默认未锁定）。</summary>
        public void ApplyResult(bool granted, bool held, ulong ownerClientId)
        {
            ApplyResult(granted, held, ownerClientId, false);
        }

        /// <summary>应用 Host 的占用/锁定结果；锁定后忽略非最终位姿。</summary>
        public void ApplyResult(bool granted, bool held, ulong ownerClientId, bool locked)
        {
            NetworkManager manager = NetworkManager.Singleton;
            ulong localId = manager != null && manager.IsListening ? manager.LocalClientId : 0;

            bool wasHeld = localHeld;
            pendingGrab = false;
            if (locked)
            {
                remoteLocked = true;
            }

            localHeld = granted && held && ownerClientId == localId;
            networkBlocked = held && ownerClientId != localId;

            if (!held || localHeld || wasHeld != localHeld)
            {
                ClearInterpolationBuffer();
            }

            ApplyManipulatorOwnership();

            if (granted)
            {
                grabPoseCaptured = false;
            }

            if (!granted)
            {
                BpfNetLog.Warning(LogTag, "result_denied", "抓取请求被 Host 拒绝/撤销：" + id);
                if (wasHeld)
                {
                    CancelSelectionOnly();
                    localHeld = false;
                    networkBlocked = false;
                    grabPoseCaptured = false;
                    ClearInterpolationBuffer();
                    ApplyManipulatorOwnership();
                }
                else
                {
                    RestoreLocalGrab();
                }
            }
        }

        private void CancelSelectionOnly()
        {
            if (manipulator != null && manipulator.isSelected)
            {
                XRInteractionManager interactionManager = manipulator.interactionManager;
                if (interactionManager != null)
                {
                    interactionManager.CancelInteractableSelection(manipulator);
                }
            }
        }

        /// <summary>Host 拒绝抓取时的本地回弹：取消选择并回到抓取前位姿。</summary>
        private void RestoreLocalGrab()
        {
            CancelSelectionOnly();

            if (grabPoseCaptured)
            {
                transform.SetPositionAndRotation(grabStartPosition, grabStartRotation);
                grabPoseCaptured = false;
            }

            Rigidbody body = GetComponent<Rigidbody>();
            if (body != null)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }

            localHeld = false;
            pendingGrab = false;
            networkBlocked = false;
            ClearInterpolationBuffer();
            ApplyManipulatorOwnership();
        }

        /// <summary>
        /// 非拥有者收到位姿：会话空间转本机空间后喂双快照缓冲。
        /// held=false 的释放帧直接硬对齐。
        ///
        /// 插值模型（延后渲染）：渲染时刻取 Time.time - interpolationWindow，
        /// 在前后两帧快照之间 Lerp。空闲后第一帧把"当前状态"当作
        /// interpolationWindow 秒前的快照，保证从原位平滑出发；
        /// 直接按"当前时刻"渲染会让首帧瞬移到目标。
        /// </summary>
        public void FeedRemotePose(BpfInteractivePosePayload payload)
        {
            FeedRemotePose(payload, false);
        }

        public void FeedRemotePose(BpfInteractivePosePayload payload, bool forceHardAlign)
        {
            if (localHeld)
            {
                return; // 自己抓着，以本机 MRTK 驱动为准
            }

            bool isFinal = (payload.flags & BpfInteractivePoseFlags.Final) != 0;
            bool isLocked = (payload.flags & BpfInteractivePoseFlags.Locked) != 0;
            if (remoteLocked && !isFinal && !isLocked)
            {
                return;
            }

            if (isLocked)
            {
                remoteLocked = true;
            }

            BpfSessionTransform sessionTransform = BpfSessionCalibration.LocalTransform;
            Vector3 rawPosition = new Vector3(payload.posX, payload.posY, payload.posZ);
            Quaternion rawRotation = new Quaternion(
                payload.rotX, payload.rotY, payload.rotZ, payload.rotW).normalized;

            Vector3 position = sessionTransform.valid
                ? sessionTransform.ApplyInverseToPosition(rawPosition)
                : rawPosition;
            Quaternion rotation = sessionTransform.valid
                ? sessionTransform.ApplyInverseToRotation(rawRotation)
                : rawRotation;

            if (forceHardAlign || isFinal || isLocked || !payload.held)
            {
                // 释放/最终/锁定帧：硬对齐，不留插值尾巴
                previousPosition = latestPosition = position;
                previousRotation = latestRotation = rotation;
                previousReceiveTime = latestReceiveTime = Time.time;
                hasPrevious = true;
                transform.SetPositionAndRotation(position, rotation);
                return;
            }

            if (!hasPrevious)
            {
                // 空闲后第一帧：当前状态视为一个插值窗口前的快照
                previousPosition = transform.position;
                previousRotation = transform.rotation;
                previousReceiveTime = Time.time - interpolationWindow;
            }
            else
            {
                previousPosition = latestPosition;
                previousRotation = latestRotation;
                previousReceiveTime = latestReceiveTime;
            }

            latestPosition = position;
            latestRotation = rotation;
            latestReceiveTime = Time.time;
            hasPrevious = true;
        }

        /// <summary>接收端连续插值：延后一个窗口，在双快照之间 Lerp/Slerp。</summary>
        private void UpdateRemoteInterpolation()
        {
            if (!hasPrevious)
            {
                return;
            }

            float renderTime = Time.time - interpolationWindow;
            float span = latestReceiveTime - previousReceiveTime;
            float t = span > 0.0001f
                ? Mathf.Clamp01((renderTime - previousReceiveTime) / span)
                : 1f;

            Vector3 position = Vector3.Lerp(previousPosition, latestPosition, t);
            Quaternion rotation = Quaternion.Slerp(previousRotation, latestRotation, t);
            transform.SetPositionAndRotation(position, rotation);
        }

        private void ClearInterpolationBuffer()
        {
            hasPrevious = false;
            previousPosition = latestPosition = transform.position;
            previousRotation = latestRotation = transform.rotation;
            previousReceiveTime = latestReceiveTime = Time.time;
        }

        /// <summary>
        /// Host 仲裁结果落到本机视图：只更新网络占用门控。
        /// 与 <see cref="ApplyResult"/> 分开，避免 Host 侧误走“请求被拒回弹”，
        /// 取消 Host 自己正握着物体的选择。
        /// </summary>
        public void ApplyNetworkOwnership(bool held, ulong ownerClientId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            ulong localId = manager != null && manager.IsListening ? manager.LocalClientId : 0;
            networkBlocked = held && ownerClientId != localId;
            ApplyManipulatorOwnership();
        }

        /// <summary>Host 应用权威占用结果，不改写 Host 自身拖拽输入。</summary>
        public void ApplyHostClaimState(bool held, ulong ownerClientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : NetworkManager.Singleton;
            ulong localId = manager != null && manager.IsListening ? manager.LocalClientId : 0;
            networkBlocked = held && ownerClientId != localId;
            if (!held || ownerClientId != localId)
            {
                localHeld = false;
            }

            if (!held)
            {
                ClearInterpolationBuffer();
            }

            ApplyManipulatorOwnership();
        }

        /// <summary>Host 应用客户端上报或释放请求携带的权威位姿（直接应用，不插值）。</summary>
        public void ApplyHostStreamPose(Vector3 localPosition, Quaternion localRotation)
        {
            transform.SetPositionAndRotation(localPosition, localRotation);
            previousPosition = latestPosition = localPosition;
            previousRotation = latestRotation = localRotation;
            previousReceiveTime = latestReceiveTime = Time.time;
            hasPrevious = true;
        }

        public void SetLocked(bool locked)
        {
            remoteLocked = locked;
        }

        /// <summary>快照/诊断读取当前本机变换与状态。</summary>
        public void GetNetworkPose(out Vector3 localPosition, out Quaternion localRotation,
            out bool held, out ulong ownerClientId, out uint seq, out byte flags)
        {
            localPosition = transform.position;
            localRotation = transform.rotation;
            NetworkManager manager = NetworkManager.Singleton;
            ulong localId = manager != null && manager.IsListening ? manager.LocalClientId : 0;
            held = localHeld || networkBlocked;
            ownerClientId = localHeld ? localId : 0;
            seq = ownerSeq;
            flags = BpfInteractivePoseFlags.None;
            if (remoteLocked)
            {
                flags |= BpfInteractivePoseFlags.Locked;
            }

            if (held)
            {
                flags |= BpfInteractivePoseFlags.Held;
            }
        }

        public void ResetSessionState()
        {
            localHeld = false;
            pendingGrab = false;
            networkBlocked = false;
            remoteLocked = false;
            grabPoseCaptured = false;
            ownerSeq = 0;
            sendTimer = 0f;
            ClearInterpolationBuffer();
            ApplyManipulatorOwnership();
        }

        /// <summary>
        /// 被其他客户端占着时禁用本机 Manipulator（本地抢不到，也不和
        /// 插值打架）；空闲或自己占着时启用。
        /// 只登记网络门控，最终开关由 <see cref="BpfGrabGate"/> 汇总步骤
        /// 与前置条件后统一写入，避免网络释放覆盖未激活步骤。
        /// </summary>
        private void ApplyManipulatorOwnership()
        {
            if (manipulator == null)
            {
                return;
            }

            if (grabGate == null)
            {
                grabGate = BpfGrabGate.For(manipulator);
            }

            if (grabGate != null)
            {
                grabGate.SetGate(this, !networkBlocked);
            }
        }
    }
}
