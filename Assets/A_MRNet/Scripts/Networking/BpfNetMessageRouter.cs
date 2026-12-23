using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 命名消息集中注册与分发点。
    ///
    /// 只在 NetworkManager 完成 StartHost/StartClient 之后再注册——
    /// CustomMessagingManager 随会话创建/销毁，早注册会丢。
    /// 会话停止后自动复位，下次会话重新注册。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfNetMessageRouter : MonoBehaviour
    {
        private const string LogTag = "Bpf|MessageRouter";

        private bool registered;

        private void Update()
        {
            NetworkManager manager = ResolveManager();
            if (manager == null)
            {
                return;
            }

            if (!manager.IsListening)
            {
                registered = false;
                return;
            }

            if (registered)
            {
                return;
            }

            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
            {
                return;
            }

            messaging.RegisterNamedMessageHandler(BpfNetMessage.PlayerPose, BpfPlayerPoseSync.HandlePoseMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.CalibrationReport, BpfSessionCalibration.HandleCalibrationReport);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.CalibrationComplete, BpfSessionCalibration.HandleCalibrationResult);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.InteractionRequest, BpfTexCoreNetworkBridge.HandleInteractionRequest);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.TopicState, BpfCollaborationRuntime.HandleTopicStateMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.ObjectSnapshot, BpfCollaborationRuntime.HandleObjectSnapshotMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.SessionSnapshotRequest, BpfCollaborationRuntime.HandleSessionSnapshotRequestMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.StateCommit, BpfCollaborationRuntime.HandleStateCommitMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.StateAck, BpfCollaborationRuntime.HandleStateAckMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.SyncHeartbeat, BpfCollaborationRuntime.HandleSyncHeartbeatMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.SnapshotManifest, BpfCollaborationRuntime.HandleSnapshotManifestMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.ContinuousPreview, BpfCollaborationRuntime.HandleContinuousPreviewMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.InteractiveRequest, BpfInteractiveObject.HandleInteractiveRequest);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.InteractiveResult, BpfInteractiveObject.HandleInteractiveResult);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.InteractivePose, BpfInteractiveObject.HandleInteractivePose);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.InteractiveSnapshot, BpfInteractiveRegistry.HandleInteractiveSnapshot);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.AvEvent, BpfSessionAVSync.HandleAvEvent);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.AvActionRequest, BpfSessionAVSync.HandleAvActionRequest);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackSpawnRequest, BpfRackAssemblyNetwork.HandleSpawnRequest);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackSpawn, BpfRackAssemblyNetwork.HandleSpawn);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackSnapshot, BpfRackAssemblyNetwork.HandleSnapshot);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackSpawnResult, BpfRackAssemblyNetwork.HandleSpawnResult);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackDespawn, BpfRackAssemblyNetwork.HandleDespawn);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackPlacementRequest, BpfRackAssemblyNetwork.HandlePlacementRequest);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.RackPlacementResult, BpfRackAssemblyNetwork.HandlePlacementResult);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.BusinessResult, BpfCollaborationRuntime.HandleBusinessResultMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.CollaborationState, BpfCollaborationRuntime.HandleCollaborationStateMessage);
            messaging.RegisterNamedMessageHandler(
                BpfNetMessage.SceneMirror, BpfSceneMirror.HandleMessage);

            registered = true;
            BpfNetLog.Info(LogTag, "handlers_registered",
                "命名消息处理器已注册（isServer=" + manager.IsServer + "）");
        }

        private static NetworkManager ResolveManager()
        {
            if (BpfNetworkBootstrap.Exists)
            {
                return BpfNetworkBootstrap.Instance.NetworkManager;
            }

            return NetworkManager.Singleton;
        }
    }
}
