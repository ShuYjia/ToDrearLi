using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 音视频同步（阶段 4）。
    ///
    /// 挂接方式：自装配到网络根（与 BpfTexCoreNetworkBridge 同一模式），
    /// Awake 时给 TexCore_AudioManager / TexCore_VideoManager 安装静态
    /// 观察者拦截器（Action，不影响本地播放，仅决定是否广播）。
    ///
    /// 同步模型：
    ///   - 只有 Host 广播（NGO 客户端不能群发，见 BpfNetSend）；
    ///   - 事件携带 startServerTime = ServerTime + leadTime（默认 150ms），
    ///     吸收网络抖动，双端播放误差目标 &lt; 100ms；
    ///   - Client 收到后换算成本地时刻排程，Update 到点执行，
    ///     过期事件（delay &lt;= 0）立即播放；
    ///   - Host 自己的客户端会收到回声，按 senderClientId == LocalClientId 去重；
    ///   - Client 本地执行播放时不会再广播（拦截器只认 IsServer），无回环。
    ///
    /// 步骤语音（ narration ）：广播 stepIndex，各端用自己题目面板上的
    /// TexCore_StepVoiceProfile 按索引解析本地 clip——clip 引用不可跨机
    /// 序列化，但两端题目相同、索引相同，解析结果一致。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfSessionAVSync : MonoBehaviour
    {
        private const string LogTag = "Bpf|AVSync";

        // 与 BpfAvEventPayload.kind 对应的字符串标签（管理器侧用，免引用 Bpf 类型）
        private const string KindAudio = "audio";
        private const string KindBgm = "bgm";
        private const string KindStepVoice = "stepvoice";
        private const string KindStepVoiceStop = "stepvoicestop";
        private const string KindVideo = "video";
        private const string KindVideoPause = "videopause";
        private const string KindVideoResume = "videoresume";
        private const string KindVideoStop = "videostop";

        [Tooltip("起播提前量（秒）：Host 广播时刻相对本地播放提前多久，吸收网络抖动。")]
        [SerializeField] private float leadTime = 0.15f;

        [Tooltip("单端最多缓存的待播事件数，超出丢弃最旧的。")]
        [SerializeField] private int maxPending = 32;

        public static BpfSessionAVSync Instance { get; private set; }

        /// <summary>诊断用：Host 已广播的音视频事件数。</summary>
        public static int EventsBroadcast { get; private set; }

        /// <summary>诊断用：本机已执行的排程播放数（Client 路径）。</summary>
        public static int EventsExecuted { get; private set; }

        private int eventCounter;
        private readonly List<PendingAvEvent> pending = new List<PendingAvEvent>();
        private bool applyingRemote;
        private bool executingAuthoritative;
        private bool hasLastAvState;
        private byte lastAvKind;
        private byte lastAvState;
        private string lastAvAsset = string.Empty;
        private double lastAvArgument;
        private int videoPlaybackState;
        private string currentVideoAsset = string.Empty;

        private struct SeenAvEvent
        {
            public int EventId;
            public double StartServerTime;
        }

        private readonly List<SeenAvEvent> seenEvents = new List<SeenAvEvent>();

        private struct PendingAvEvent
        {
            public int EventId;
            public byte Kind;
            public byte State;
            public string AssetName;
            public double Argument;
            public double FireLocalTime;
        }

        private void Awake()
        {
            Instance = this;
            TexCore_AudioManager.AvPlayInterceptor = OnAudioPlay;
            TexCore_VideoManager.AvPlayInterceptor = OnVideoPlay;
            BpfNetLog.Info(LogTag, "interceptors_installed",
                "音视频播放拦截器已安装（lead=" + leadTime.ToString("F2") + "s）");
        }

        private void OnDestroy()
        {
            if (TexCore_AudioManager.AvPlayInterceptor != null
                && TexCore_AudioManager.AvPlayInterceptor.Equals(
                    (System.Action<string, string, double>)OnAudioPlay))
            {
                TexCore_AudioManager.AvPlayInterceptor = null;
            }

            if (TexCore_VideoManager.AvPlayInterceptor != null
                && TexCore_VideoManager.AvPlayInterceptor.Equals(
                    (System.Action<string, string, double>)OnVideoPlay))
            {
                TexCore_VideoManager.AvPlayInterceptor = null;
            }

            pending.Clear();
            seenEvents.Clear();

            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void Update()
        {
            if (pending.Count == 0)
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

            double now = manager.LocalTime.Time;
            for (int i = 0; i < pending.Count;)
            {
                if (now >= pending[i].FireLocalTime)
                {
                    PendingAvEvent e = pending[i];
                    pending.RemoveAt(i);
                    ExecuteLocal(e);
                }
                else
                {
                    i++;
                }
            }
        }

        // ------------------------------------------------------------ 广播（Host）

        private void OnAudioPlay(string kind, string assetName, double argument)
        {
            if (applyingRemote || executingAuthoritative)
            {
                return;
            }

            Broadcast(kind, assetName, argument);
        }

        private void OnVideoPlay(string kind, string assetName, double argument)
        {
            if (applyingRemote || executingAuthoritative)
            {
                return;
            }

            Broadcast(kind, assetName, argument);
        }

        private void Broadcast(string kind, string assetName, double argument)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;

            // 只有 Host 广播；Client 的本地播放（含执行远端事件）不透传。
            // 单机（未建房）时同样不广播，行为与改造前一致。
            if (manager == null || !manager.IsListening || !manager.IsServer ||
                executingAuthoritative)
            {
                return;
            }

            byte kindCode;
            byte state;
            MapKind(kind, out kindCode, out state);
            string normalizedAsset = assetName ?? string.Empty;
            RecordHostState(kindCode, state, normalizedAsset, argument);

            BpfAvEventPayload payload = new BpfAvEventPayload
            {
                eventId = ++eventCounter,
                startServerTime = manager.ServerTime.Time + leadTime,
                state = state,
                kind = kindCode,
                argument = argument,
                assetName = new FixedString64Bytes(normalizedAsset),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessageToAll(
                        BpfNetMessage.AvEvent, writer, NetworkDelivery.Reliable);
                }

                BpfNetLog.Info(LogTag, "event_broadcast",
                    kind + "/" + normalizedAsset + " @" + payload.startServerTime.ToString("F2"));
                EventsBroadcast++;
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "broadcast_failed", e.Message);
            }
        }

        private void RecordHostState(byte kindCode, byte state, string assetName, double argument)
        {
            hasLastAvState = true;
            lastAvKind = kindCode;
            lastAvState = state;
            lastAvAsset = assetName ?? string.Empty;
            lastAvArgument = argument;

            switch (kindCode)
            {
                case 4:
                    currentVideoAsset = assetName ?? string.Empty;
                    videoPlaybackState = 1;
                    break;
                case 5:
                    videoPlaybackState = 2;
                    break;
                case 6:
                    videoPlaybackState = 1;
                    break;
                case 7:
                    videoPlaybackState = 0;
                    currentVideoAsset = string.Empty;
                    break;
            }
        }

        /// <summary>
        /// Client 本地音视频操作转发：共享房间内非 Host 且非远端回放时，发送 AvActionRequest
        /// 并返回 true，调用方立即 return，等 Host 执行后通过 AvEvent 广播回本端再实际执行。
        /// </summary>
        public static bool TryForwardClientAction(string kind, string assetName, double argument)
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsListening || manager.IsServer)
            {
                return false;
            }

            if (boot.RoomService == null || !boot.RoomService.IsInRoom)
            {
                return false;
            }

            if (Instance != null && (Instance.applyingRemote || Instance.executingAuthoritative))
            {
                return false;
            }

            if (!IsKnownKind(kind))
            {
                return false;
            }

            byte kindCode;
            byte state;
            MapKind(kind, out kindCode, out state);
            BpfAvActionRequestPayload payload = new BpfAvActionRequestPayload
            {
                clientId = manager.LocalClientId,
                kind = kindCode,
                state = state,
                argument = argument,
                assetName = new FixedString64Bytes(assetName ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessage(
                        BpfNetMessage.AvActionRequest, NetworkManager.ServerClientId,
                        writer, NetworkDelivery.Reliable);
                }

                BpfNetLog.Info(LogTag, "action_forwarded_to_host",
                    kind + "/" + (assetName ?? string.Empty));
                return true;
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "action_forward_failed", e.Message);
                return true;
            }
        }

        private static bool IsKnownKind(string kind)
        {
            switch (kind)
            {
                case KindAudio:
                case KindBgm:
                case KindStepVoice:
                case KindStepVoiceStop:
                case KindVideo:
                case KindVideoPause:
                case KindVideoResume:
                case KindVideoStop:
                    return true;
                default:
                    return false;
            }
        }

        private static string UnmapKind(byte kindCode)
        {
            switch (kindCode)
            {
                case 0: return KindAudio;
                case 1: return KindBgm;
                case 2: return KindStepVoice;
                case 3: return KindStepVoiceStop;
                case 4: return KindVideo;
                case 5: return KindVideoPause;
                case 6: return KindVideoResume;
                case 7: return KindVideoStop;
                default: return string.Empty;
            }
        }

        /// <summary>Host 收到 Client 音视频操作请求：校验后在 Host 本机执行并广播一次。</summary>
        public static void HandleAvActionRequest(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfAvActionRequestPayload payload);
            if (Instance == null)
            {
                return;
            }

            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsListening || !manager.IsServer)
            {
                return;
            }

            if (payload.kind > 7)
            {
                BpfNetLog.Warning(LogTag, "action_rejected",
                    "未知 AV kind=" + payload.kind + " from=" + senderClientId);
                return;
            }

            string kind = UnmapKind(payload.kind);
            string assetName = payload.assetName.ToString();
            double argument = payload.argument;
            if ((payload.kind == 0 || payload.kind == 1 || payload.kind == 2 ||
                 payload.kind == 4) && string.IsNullOrEmpty(assetName))
            {
                BpfNetLog.Warning(LogTag, "action_rejected",
                    "缺少资产名 kind=" + payload.kind + " from=" + senderClientId);
                return;
            }

            PendingAvEvent e = new PendingAvEvent
            {
                EventId = 0,
                Kind = payload.kind,
                State = payload.state,
                AssetName = assetName,
                Argument = argument,
                FireLocalTime = 0,
            };

            Instance.executingAuthoritative = true;
            try
            {
                Instance.ExecuteLocal(e);
            }
            finally
            {
                Instance.executingAuthoritative = false;
            }

            // ExecuteLocal 期间拦截器已被 executingAuthoritative 抑制，这里统一广播一次，
            // 保证发起 Client 也通过 AvEvent 路径执行同一状态变化。
            Instance.Broadcast(kind, assetName, argument);
            BpfNetLog.Info(LogTag, "action_executed",
                "from=" + senderClientId + " " + kind + "/" + assetName);
        }

        /// <summary>晚加入/重连快照提交后补发当前音视频状态（视频已停止时补发 videostop）。</summary>
        public void SendCurrentVideoStateTo(ulong clientId)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsListening || !manager.IsServer || !hasLastAvState)
            {
                return;
            }

            if (videoPlaybackState == 1 && !string.IsNullOrEmpty(currentVideoAsset))
            {
                SendAvEventToClient(clientId, 4, 0, currentVideoAsset, 0, 0);
            }
            else if (videoPlaybackState == 2)
            {
                if (!string.IsNullOrEmpty(currentVideoAsset))
                {
                    SendAvEventToClient(clientId, 4, 0, currentVideoAsset, 0, 0);
                    SendAvEventToClient(clientId, 5, 1, string.Empty, 0, 0.25);
                }
                else
                {
                    SendAvEventToClient(clientId, 5, 1, string.Empty, 0, 0);
                }
            }
            else if (lastAvKind == 7)
            {
                SendAvEventToClient(clientId, 7, 2, string.Empty, 0, 0);
            }
            else
            {
                SendAvEventToClient(clientId, lastAvKind, lastAvState, lastAvAsset, lastAvArgument, 0);
            }

            BpfNetLog.Info(LogTag, "late_join_state_sent",
                "client=" + clientId + " videoState=" + videoPlaybackState
                + " lastKind=" + lastAvKind + " asset=" + currentVideoAsset);
        }

        private void SendAvEventToClient(ulong clientId, byte kindCode, byte state,
            string assetName, double argument, double extraDelay)
        {
            NetworkManager manager = BpfNetworkBootstrap.Instance != null
                ? BpfNetworkBootstrap.Instance.NetworkManager
                : null;
            if (manager == null || !manager.IsServer)
            {
                return;
            }

            BpfAvEventPayload payload = new BpfAvEventPayload
            {
                eventId = ++eventCounter,
                startServerTime = manager.ServerTime.Time + leadTime + extraDelay,
                state = state,
                kind = kindCode,
                argument = argument,
                assetName = new FixedString64Bytes(assetName ?? string.Empty),
            };

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
                {
                    writer.WriteNetworkSerializable(payload);
                    manager.CustomMessagingManager.SendNamedMessage(
                        BpfNetMessage.AvEvent, clientId, writer, NetworkDelivery.Reliable);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "late_join_state_failed", e.Message);
            }
        }

        private static void MapKind(string kind, out byte kindCode, out byte state)
        {
            state = 0; // play
            switch (kind)
            {
                case KindAudio: kindCode = 0; break;
                case KindBgm: kindCode = 1; break;
                case KindStepVoice: kindCode = 2; break;
                case KindStepVoiceStop: kindCode = 3; state = 2; break;
                case KindVideo: kindCode = 4; break;
                case KindVideoPause: kindCode = 5; state = 1; break;
                case KindVideoResume: kindCode = 6; break;
                case KindVideoStop: kindCode = 7; state = 2; break;
                default: kindCode = 0; break;
            }
        }

        // ------------------------------------------------------------ 接收（Client）

        /// <summary>Client 收到音视频事件：换算本地起播时刻后排程。</summary>
        public static void HandleAvEvent(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadNetworkSerializable(out BpfAvEventPayload payload);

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

            // Host 自己的回声（SendNamedMessageToAll 含本机客户端）
            if (senderClientId == manager.LocalClientId)
            {
                return;
            }

            if (Instance.HasSeenEvent(payload))
            {
                return;
            }

            double delay = payload.startServerTime - manager.ServerTime.Time;
            double fireLocalTime = manager.LocalTime.Time + (delay > 0 ? delay : 0);

            PendingAvEvent e = new PendingAvEvent
            {
                EventId = payload.eventId,
                Kind = payload.kind,
                State = payload.state,
                AssetName = payload.assetName.ToString(),
                Argument = payload.argument,
                FireLocalTime = fireLocalTime,
            };

            Instance.Enqueue(e);
        }

        private bool HasSeenEvent(BpfAvEventPayload payload)
        {
            for (int i = 0; i < seenEvents.Count; i++)
            {
                if (seenEvents[i].EventId == payload.eventId &&
                    System.Math.Abs(seenEvents[i].StartServerTime - payload.startServerTime) < 0.0001)
                {
                    return true;
                }
            }

            if (seenEvents.Count >= 64)
            {
                seenEvents.RemoveAt(0);
            }

            seenEvents.Add(new SeenAvEvent
            {
                EventId = payload.eventId,
                StartServerTime = payload.startServerTime,
            });
            return false;
        }

        private void Enqueue(PendingAvEvent e)
        {
            while (pending.Count >= maxPending)
            {
                pending.RemoveAt(0); // 丢最旧，防时钟异常把队列撑爆
            }

            pending.Add(e);
        }

        /// <summary>到点在本地执行播放（不触发广播：拦截器只认 IsServer）。</summary>
        private void ExecuteLocal(PendingAvEvent e)
        {
            TexCore_AudioManager audio = TexCore_AudioManager.self;
            TexCore_VideoManager video = TexCore_VideoManager.self;

            bool previousApplyingRemote = applyingRemote;
            applyingRemote = true;
            try
            {
                switch (e.Kind)
                {
                    case 0:
                        if (audio != null) audio.PlayAudio(e.AssetName);
                        break;
                    case 1:
                        if (audio != null) audio.PlayBGM(e.AssetName);
                        break;
                    case 2:
                        PlayStepVoiceLocal(audio, e);
                        break;
                    case 3:
                        if (audio != null) audio.StopStepVoice();
                        break;
                    case 4:
                        if (video != null) video.Play(e.AssetName);
                        break;
                    case 5:
                        if (video != null) video.PauseDirect();
                        break;
                    case 6:
                        if (video != null) video.ResumeDirect();
                        break;
                    case 7:
                        if (video != null) video.Exit();
                        break;
                    default:
                        break;
                }
            }
            finally
            {
                applyingRemote = previousApplyingRemote;
            }

            BpfNetLog.Info(LogTag, "event_executed",
                "kind=" + e.Kind + " name=" + e.AssetName + " delay=" + e.Argument.ToString("F2"));
            EventsExecuted++;
        }

        /// <summary>
        /// 步骤语音本地解析：按 stepIndex 从本题目板的 StepVoiceProfile 取 clip，
        /// 音量也用本地配置（各端题目数据一致，解析结果一致）。
        /// </summary>
        private static void PlayStepVoiceLocal(TexCore_AudioManager audio, PendingAvEvent e)
        {
            if (audio == null)
            {
                return;
            }

            int stepIndex = (int)e.Argument;
            TexCore_StepVoiceProfile profile = Object.FindObjectOfType<TexCore_StepVoiceProfile>();
            AudioClip clip = profile != null ? profile.GetClip(stepIndex) : null;
            float volume = profile != null ? profile.volume : 1f;

            audio.PlayStepVoice(clip, volume, default);
        }
    }
}
