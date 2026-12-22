using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// 全员协作公共请求入口：所有成员（Host / Client）的流程导航与业务操作统一经此裁决。
    ///
    /// 返回语义与 <see cref="BpfStepVerdict"/> 一致：
    ///   Local    单机 / Host：调用方继续执行原有本地业务逻辑（Host 本地变化由运行时同步广播）；
    ///   Deferred Client 请求已发往 Host，本地不得改业务状态；
    ///   Blocked  会话阶段不允许或快照未就绪，本次操作不生效。
    /// </summary>
    public static class BpfCollaborationRequestApi
    {
        private const string LogTag = "Bpf|CollabApi";

        public static bool IsInSharedSession()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            return boot != null && boot.RoomService != null && boot.RoomService.IsInRoom &&
                boot.NetworkManager != null && boot.NetworkManager.IsListening;
        }

        public static bool IsPlayingClient()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            return boot != null && boot.RoomService != null && boot.RoomService.IsInRoom &&
                boot.NetworkManager != null && boot.NetworkManager.IsListening &&
                !boot.NetworkManager.IsHost && boot.SessionPhase == BpfSessionPhase.Playing;
        }

        public static bool IsSupportedActiveNode()
        {
            return BpfCollaborationScope.IsSupportedNode(BpfStepAuthority.ActiveNodeName());
        }

        /// <summary>流程导航：切模块/切题/下一步/跳过/退出/确认。</summary>
        public static BpfStepVerdict RequestFlow(BpfFlowAction action, string targetNode = null,
            string targetTopic = null, string targetPath = null)
        {
            if (!IsInSharedSession())
            {
                return BpfStepVerdict.Local;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "flow_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，流程操作暂不可用");
                return BpfStepVerdict.Blocked;
            }

            if (boot.NetworkManager.IsHost)
            {
                return BpfStepVerdict.Local;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime == null || !runtime.ClientSnapshotReady)
            {
                BpfStepAuthority.NotifyPendingToUser();
                return BpfStepVerdict.Blocked;
            }

            string special = BpfCollabJson.FromPairs(
                "flow", action.ToString(),
                "targetNode", targetNode ?? string.Empty,
                "targetTopic", targetTopic ?? string.Empty,
                "targetPath", targetPath ?? string.Empty);

            bool sent = runtime.SendClientRequest(
                BpfOperationKind.FlowNavigate,
                action.ToString(),
                default,
                string.Empty,
                special,
                targetPath ?? string.Empty);
            if (!sent)
            {
                return BpfStepVerdict.Blocked;
            }

            BpfStepAuthority.NotifyPendingToUser();
            return BpfStepVerdict.Deferred;
        }

        /// <summary>通用业务操作请求（点击/选择/输入/绘制/贴码/抓取/放置等）。</summary>
        public static BpfStepVerdict RequestOperation(BpfOperationKind kind, string actionKey,
            GameObject target, string inputData = null, string specialState = null)
        {
            if (!IsInSharedSession())
            {
                return BpfStepVerdict.Local;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "operation_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，业务操作暂不可用");
                return BpfStepVerdict.Blocked;
            }

            if (boot.NetworkManager.IsHost)
            {
                return BpfStepVerdict.Local;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime == null || !runtime.ClientSnapshotReady)
            {
                BpfStepAuthority.NotifyPendingToUser();
                return BpfStepVerdict.Blocked;
            }

            BpfObjectId id = target != null
                ? BpfObjectIds.For(target, SceneManager.GetActiveScene().name)
                : default;
            string path = target != null ? BpfStepAuthority.BuildPath(target.transform) : string.Empty;

            bool sent = runtime.SendClientRequest(kind, actionKey, id, inputData, specialState, path);
            if (!sent)
            {
                return BpfStepVerdict.Blocked;
            }

            BpfStepAuthority.NotifyPendingToUser();
            return BpfStepVerdict.Deferred;
        }

        /// <summary>模块专用操作：actionKey 约定为 `ModuleKey|command`。</summary>
        public static BpfStepVerdict RequestModuleAction(string moduleKey, string actionKey,
            string data = null, GameObject target = null)
        {
            string combined = string.IsNullOrEmpty(moduleKey)
                ? actionKey ?? string.Empty
                : moduleKey + "|" + (actionKey ?? string.Empty);
            string special = BpfCollabJson.FromPairs(
                "moduleKey", moduleKey ?? string.Empty,
                "command", actionKey ?? string.Empty,
                "data", data ?? string.Empty);
            return RequestOperation(BpfOperationKind.ModuleAction, combined, target, data, special);
        }

        /// <summary>步骤报告器完成请求（原 BpfStepAuthority.BeginUserCompletion 路径）。</summary>
        public static BpfStepVerdict RequestCompletion(GameObject reporter, string reason)
        {
            if (!IsInSharedSession())
            {
                return BpfStepVerdict.Local;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "completion_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，步骤操作暂不可用（需先完成校准）");
                return BpfStepVerdict.Blocked;
            }

            if (boot.NetworkManager.IsHost)
            {
                return BpfStepVerdict.Local;
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime == null || !runtime.ClientSnapshotReady)
            {
                BpfStepAuthority.NotifyPendingToUser();
                return BpfStepVerdict.Blocked;
            }

            if (reporter == null)
            {
                return BpfStepVerdict.Blocked;
            }

            BpfObjectId id = BpfObjectIds.For(reporter, SceneManager.GetActiveScene().name);
            string path = BpfStepAuthority.BuildPath(reporter.transform);
            string special = BpfCollabJson.FromPairs(
                "reason", reason ?? "step",
                "reporter", reporter.name);
            bool sent = runtime.SendClientRequest(
                BpfOperationKind.ModuleComplete,
                reporter.name,
                id,
                reason ?? "step",
                special,
                path);
            if (!sent)
            {
                return BpfStepVerdict.Blocked;
            }

            BpfStepAuthority.NotifyPendingToUser();
            return BpfStepVerdict.Deferred;
        }
    }
}
