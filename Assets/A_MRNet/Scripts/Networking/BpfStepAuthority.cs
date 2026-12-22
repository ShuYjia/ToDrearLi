using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>步骤完成请求的本地裁决结果。</summary>
    public enum BpfStepVerdict
    {
        /// <summary>无会话或本机就是 Host：照原来的本地流程执行。</summary>
        Local,

        /// <summary>本机是 Client：请求已上报 Host，本地不得改动步骤状态。</summary>
        Deferred,

        /// <summary>会话未进入可操作阶段：拒绝，本地不改。</summary>
        Blocked,
    }

    /// <summary>
    /// 用户驱动完成的步骤报告器（03 场景实际使用的 ClickObject / PressableButton /
    /// OrderedPlacement / Grab / PassiveUIEvent 等）。
    ///
    /// 联机下步骤状态必须由 Host 产生：
    ///   - Host 收到 Client 的完成请求时，用 <see cref="ApplyRemoteCompletion"/>
    ///     把「该客户端已完成」补到本机同一份报告器上，再执行原业务分发；
    ///   - Client 收到题目状态镜像时，用 <see cref="MarkCompletedByNetwork"/>
    ///     把自己落在当前步骤之前的报告器追平成已完成，避免前置条件永远不满足。
    /// </summary>
    public interface IBpfNetworkStepReporter
    {
        void ApplyRemoteCompletion(ulong senderClientId);

        void MarkCompletedByNetwork();
    }

    /// <summary>
    /// 步骤完成的权威裁决点。所有「用户操作导致步骤完成」的入口都先问这里，
    /// 返回 <see cref="BpfStepVerdict.Deferred"/> 时本地只能发请求、不能改状态。
    ///
    /// 无会话（单机）时恒定返回 <see cref="BpfStepVerdict.Local"/>，
    /// 原单人行为逐字节不变。
    /// </summary>
    public static class BpfStepAuthority
    {
        private const string LogTag = "Bpf|StepAuthority";

        private static float lastPendingHintTime;

        /// <summary>
        /// 正在应用 Host 权威状态（切题/套用面板/模块状态）。所有模块脚本借此抑制
        /// 本地请求、自动推进与二次完成，防止远端镜像回声。
        /// </summary>
        public static bool IsRemoteApplying { get; private set; }

        public static void SetRemoteApplying(bool value)
        {
            IsRemoteApplying = value;
        }

        /// <summary>当前活动节点是否属于全员协作范围（M02、M05–M11）。</summary>
        public static bool IsCollaborationNode()
        {
            return BpfCollaborationScope.IsSupportedNode(ActiveNodeName());
        }

        /// <summary>
        /// 本地用户完成一步前的裁决。Deferred 表示已发出请求，调用方必须原样返回。
        /// </summary>
        public static BpfStepVerdict BeginUserCompletion(GameObject reporter, string reason)
        {
            if (IsRemoteApplying)
            {
                return BpfStepVerdict.Blocked;
            }

            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.RoomService == null || !boot.RoomService.IsInRoom)
            {
                return BpfStepVerdict.Local;
            }

            NetworkManager manager = boot.NetworkManager;
            if (manager == null || !manager.IsListening)
            {
                return BpfStepVerdict.Local;
            }

            if (boot.SessionPhase != BpfSessionPhase.Playing)
            {
                BpfNetLog.Warning(LogTag, "completion_blocked",
                    "会话阶段为 " + boot.SessionPhase + "，步骤操作暂不可用（需先完成校准）");
                return BpfStepVerdict.Blocked;
            }

            if (manager.IsHost)
            {
                return BpfStepVerdict.Local;
            }

            return BpfCollaborationRequestApi.RequestCompletion(reporter, reason);
        }

        /// <summary>Client 已把操作交给 Host 时的轻提示（1.5 秒内只提示一次）。</summary>
        public static void NotifyPendingToUser()
        {
            if (Time.time - lastPendingHintTime < 1.5f)
            {
                return;
            }

            lastPendingHintTime = Time.time;
            TexCore_EventCenter.Broadcast<string, float>(
                TexCore_EventType.显示提示, "已提交，等待主机确认", 1.2f);
        }

        /// <summary>
        /// 本地是否允许推进流程（切题 / 自动跳步骤）。
        /// 联机时只有 Host 可以推进；单机恒为 true。
        /// </summary>
        public static bool IsAuthorityForFlow()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            if (boot == null || boot.RoomService == null || !boot.RoomService.IsInRoom)
            {
                return true;
            }

            NetworkManager manager = boot.NetworkManager;
            if (manager == null || !manager.IsListening)
            {
                return true;
            }

            return manager.IsHost;
        }

        public static string ActiveTopicName()
        {
            PanelTopicBase panel = ResolveActiveTopicPanel();
            return panel != null && panel.datas != null ? panel.datas.name : string.Empty;
        }

        public static string ActiveNodeName()
        {
            PanelTopicBase panel = ResolveActiveTopicPanel();
            if (panel == null || panel.controlPlane == null || panel.controlPlane.datas == null)
            {
                return string.Empty;
            }

            return panel.controlPlane.datas.name;
        }

        public static int ActiveStepIndex()
        {
            PanelTopicBase panel = ResolveActiveTopicPanel();
            return panel != null ? panel.stepIndex : 0;
        }

        public static PanelTopicBase ResolveActiveTopicPanel()
        {
            TexCore_PlaneManager manager = TexCore_PlaneManager.self;
            if (manager != null && manager.activePlane != null)
            {
                PanelTopicBase active = manager.activePlane as PanelTopicBase;
                if (active != null)
                {
                    return active;
                }
            }

            // 回退：切节点/切题的空档里 activePlane 可能还停在节点面板上，
            // 这时取正在运行的那个节点面板的活动题目。
            NodePanelBase[] nodes = Object.FindObjectsOfType<NodePanelBase>(true);
            foreach (NodePanelBase node in nodes)
            {
                if (node != null && node.isActiveAndEnabled && node.activeChild != null
                    && node.activeChild.isActiveAndEnabled)
                {
                    return node.activeChild;
                }
            }

            return null;
        }

        /// <summary>
        /// 层级路径：「根/父/.../自己」。用于同名对象在活动题目内仍然冲突时消歧。
        /// </summary>
        public static string BuildPath(Transform value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            string path = value.name;
            for (Transform current = value.parent; current != null; current = current.parent)
            {
                path = current.name + "/" + path;
            }

            return path;
        }

        /// <summary>按层级路径在活动场景里逐段下行定位对象。</summary>
        public static GameObject ResolveByPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string[] segments = path.Split('/');
            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                return null;
            }

            GameObject current = null;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root.name == segments[0])
                {
                    current = root;
                    break;
                }
            }

            for (int i = 1; current != null && i < segments.Length; i++)
            {
                Transform next = current.transform.Find(segments[i]);
                current = next != null ? next.gameObject : null;
            }

            return current;
        }
    }
}
