using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Bpf.Networking
{
    /// <summary>
    /// Host 权威的 03 场景物体镜像（可见度 + 步骤物体 transform）。
    ///
    /// 背景：客户端上的步骤物体显隐/位置目前依赖本地推导（设置物体状态事件 +
    /// 各模块脚本自己 SetActive/ResetToStart）。只要某个模块在客户端走了不同分支，
    /// 或本地推导没有覆盖到，客户端就会和主机不一致（典型现象：主机只显示当前步骤
    /// 的设备，客户端把所有步骤的设备都显示出来）。
    ///
    /// 本通道让主机把自己的权威状态直接镜像给客户端：
    ///   1. 「有交互物体」「无交互物体」两个场景根下每个课程的每个「节点根」的 activeSelf；
    ///   2. TexCore_StepObj.interacterObjs 步骤树里每个步骤物体的
    ///      activeSelf + localPosition/localRotation/localScale。
    /// 刻意不镜像其余自由物体，避免覆盖客户端本地的悬停高亮、墨斗预览等临时视觉状态。
    /// 主机每 0.2s 扫描一次，只发变化项（增量）；进入场景后的首轮与每 12s 发一次全量，
    /// 新客户端加入时立即全量。客户端收到后套用并缓存在本地，每 0.12s 复检一次，
    /// 被本地脚本改回去的条目会被重新拉回主机的状态。
    /// 正在被本地玩家抓取的物体只同步可见度，不覆盖 transform。
    ///
    /// 对象标识不使用数组下标（运行期 M02/M05 会改写 stepObjs 列表），而是按场景层级
    /// 结构计算的稳定 64 位键（父键 + 节点名 + 同级序号），两端场景一致即可对齐。
    /// </summary>
    public static class BpfSceneMirror
    {
        private const string LogTag = "Bpf|SceneMirror";
        private const string BusinessSceneName = "03SingleplayerScene";
        private const string SceneRootInteractive = "有交互物体";
        private const string SceneRootPassive = "无交互物体";

        private const int MaxEntriesPerMessage = 160;
        private const float HostScanInterval = 0.2f;
        private const float HostFullRefreshInterval = 12f;
        private const float ClientReapplyInterval = 0.12f;
        private const float PositionEpsilonSqr = 0.0005f * 0.0005f;
        private const float ScaleEpsilonSqr = 0.0005f * 0.0005f;
        private const float RotationDotEpsilon = 0.99999f;

        private const byte FlagActive = 1 << 0;
        private const byte FlagTransform = 1 << 1;

        private struct Entry
        {
            public ulong key;
            public bool active;
            public bool hasTransform;
            public Vector3 position;
            public Quaternion rotation;
            public Vector3 scale;
        }

        private struct HostObject
        {
            public Transform transform;
            public ulong key;
        }

        // ---------------- Host state
        private static readonly List<HostObject> hostNodeRoots = new List<HostObject>(64);
        private static readonly Dictionary<ulong, Entry> hostLastSent = new Dictionary<ulong, Entry>(512);
        private static readonly HashSet<ulong> hostStepKeys = new HashSet<ulong>();
        private static readonly List<Transform> hostStepTransforms = new List<Transform>(512);
        private static readonly HashSet<ulong> hostScanSeen = new HashSet<ulong>();
        private static readonly List<Transform> keyChain = new List<Transform>(32);
        private static readonly List<Entry> pendingSend = new List<Entry>(1024);
        private static int hostSceneHandle = -1;
        private static int lastHostClientCount;
        private static float nextHostScanTime;
        private static float nextHostFullTime;
        private static float nextHostLogTime;
        private static int hostRevision;

        // ---------------- Client state
        private static readonly Dictionary<ulong, Entry> clientLatest = new Dictionary<ulong, Entry>(16384);
        private static Dictionary<ulong, Transform> clientIndex;
        private static int clientIndexSceneHandle = -1;
        private static float nextClientReapplyTime;
        private static float nextClientLogTime;

        public static void ResetSessionState()
        {
            hostNodeRoots.Clear();
            hostLastSent.Clear();
            hostStepKeys.Clear();
            hostStepTransforms.Clear();
            hostScanSeen.Clear();
            pendingSend.Clear();
            hostSceneHandle = -1;
            lastHostClientCount = 0;
            nextHostScanTime = 0f;
            nextHostFullTime = 0f;
            nextHostLogTime = 0f;
            hostRevision = 0;

            clientLatest.Clear();
            if (clientIndex != null)
            {
                clientIndex.Clear();
            }

            clientIndexSceneHandle = -1;
            nextClientReapplyTime = 0f;
            nextClientLogTime = 0f;
        }

        // ------------------------------------------------------------ Host

        /// <summary>Host 每帧调用（协作运行时 Update 主机分支）。</summary>
        public static void HostTick()
        {
            BpfNetworkBootstrap boot = BpfNetworkBootstrap.Instance;
            NetworkManager manager = boot != null ? boot.NetworkManager : null;
            if (manager == null || !manager.IsListening || !manager.IsServer)
            {
                return;
            }

            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || scene.name != BusinessSceneName)
            {
                hostSceneHandle = -1;
                return;
            }

            int clientCount = manager.ConnectedClientsIds.Count;
            if (clientCount <= 1)
            {
                lastHostClientCount = clientCount;
                return;
            }

            if (clientCount != lastHostClientCount)
            {
                lastHostClientCount = clientCount;
                nextHostFullTime = 0f;
            }

            float now = Time.unscaledTime;
            if (hostSceneHandle != scene.handle)
            {
                ResetHostScene(scene);
            }

            if (now < nextHostScanTime)
            {
                return;
            }

            nextHostScanTime = now + HostScanInterval;

            EnsureHostIndex(scene);
            CollectStepTransforms();

            bool full = hostRevision == 0 || now >= nextHostFullTime;
            pendingSend.Clear();
            hostScanSeen.Clear();

            for (int i = 0; i < hostNodeRoots.Count; i++)
            {
                HostObject item = hostNodeRoots[i];
                if (item.transform == null)
                {
                    continue;
                }

                if (!hostScanSeen.Add(item.key))
                {
                    continue;
                }

                ScanOne(item.transform, item.key, false, full);
            }

            for (int i = 0; i < hostStepTransforms.Count; i++)
            {
                Transform transform = hostStepTransforms[i];
                if (transform == null)
                {
                    continue;
                }

                ulong key;
                if (!TryComputeTransformKey(transform, out key) || !hostScanSeen.Add(key))
                {
                    continue;
                }

                ScanOne(transform, key, true, full);
            }

            if (pendingSend.Count == 0)
            {
                if (full)
                {
                    nextHostFullTime = now + HostFullRefreshInterval;
                }

                return;
            }

            if (full)
            {
                nextHostFullTime = now + HostFullRefreshInterval;
            }

            hostRevision++;
            int sent = 0;
            for (int start = 0; start < pendingSend.Count; start += MaxEntriesPerMessage)
            {
                int count = Mathf.Min(MaxEntriesPerMessage, pendingSend.Count - start);
                if (!SendChunk(manager, full, hostRevision, pendingSend, start, count))
                {
                    // 发送失败时不推进全量刷新计时，下一轮扫描会重发这些变化。
                    nextHostFullTime = 0f;
                    break;
                }

                sent += count;
            }

            if (now >= nextHostLogTime)
            {
                nextHostLogTime = now + 5f;
                BpfNetLog.Info(LogTag, "host_sent",
                    "场景镜像同步 full=" + full + " entries=" + sent + "/" + pendingSend.Count
                    + " rev=" + hostRevision + " nodeRoots=" + hostNodeRoots.Count
                    + " stepObjects=" + hostStepKeys.Count);
            }
        }

        private static void ResetHostScene(Scene scene)
        {
            hostNodeRoots.Clear();
            hostLastSent.Clear();
            hostStepKeys.Clear();
            hostStepTransforms.Clear();
            hostScanSeen.Clear();
            pendingSend.Clear();
            hostSceneHandle = scene.handle;
            hostRevision = 0;
            nextHostFullTime = 0f;
            nextHostScanTime = 0f;
        }

        private static void EnsureHostIndex(Scene scene)
        {
            if (hostSceneHandle == scene.handle && hostNodeRoots.Count > 0)
            {
                return;
            }

            ResetHostScene(scene);
            GameObject[] roots = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                GameObject root = roots[r];
                if (root == null)
                {
                    continue;
                }

                if (root.name != SceneRootInteractive && root.name != SceneRootPassive)
                {
                    continue;
                }

                Transform rootTransform = root.transform;
                for (int ci = 0; ci < rootTransform.childCount; ci++)
                {
                    Transform course = rootTransform.GetChild(ci);
                    if (course == null)
                    {
                        continue;
                    }

                    for (int ni = 0; ni < course.childCount; ni++)
                    {
                        Transform node = course.GetChild(ni);
                        if (node == null)
                        {
                            continue;
                        }

                        ulong key;
                        if (TryComputeTransformKey(node, out key))
                        {
                            hostNodeRoots.Add(new HostObject { transform = node, key = key });
                        }
                    }
                }
            }
        }

        private static void CollectStepTransforms()
        {
            hostStepKeys.Clear();
            hostStepTransforms.Clear();

            TexCore_StepObj stepObj = TexCore_StepObj.self;
            if (stepObj == null)
            {
                stepObj = Object.FindObjectOfType<TexCore_StepObj>(true);
            }

            if (stepObj == null || stepObj.interacterObjs == null)
            {
                return;
            }

            for (int i = 0; i < stepObj.interacterObjs.Count; i++)
            {
                NodeObjs node = stepObj.interacterObjs[i];
                if (node == null || node.nodeObjs == null)
                {
                    continue;
                }

                for (int j = 0; j < node.nodeObjs.Count; j++)
                {
                    TopicObjs topic = node.nodeObjs[j];
                    if (topic == null || topic.topicObjs == null)
                    {
                        continue;
                    }

                    for (int k = 0; k < topic.topicObjs.Count; k++)
                    {
                        StepObjs step = topic.topicObjs[k];
                        if (step == null || step.stepObjs == null)
                        {
                            continue;
                        }

                        for (int m = 0; m < step.stepObjs.Count; m++)
                        {
                            GameObject go = step.stepObjs[m];
                            if (go == null)
                            {
                                continue;
                            }

                            Transform transform = go.transform;
                            ulong key;
                            if (!TryComputeTransformKey(transform, out key))
                            {
                                continue;
                            }

                            if (hostStepKeys.Add(key))
                            {
                                hostStepTransforms.Add(transform);
                            }
                        }
                    }
                }
            }
        }

        private static void ScanOne(Transform transform, ulong key, bool forceTransform, bool full)
        {
            Entry current = default;
            current.key = key;
            current.active = transform.gameObject.activeSelf;
            current.hasTransform = forceTransform || hostStepKeys.Contains(key);
            if (current.hasTransform)
            {
                current.position = transform.localPosition;
                current.rotation = transform.localRotation;
                current.scale = transform.localScale;
            }
            else
            {
                current.position = Vector3.zero;
                current.rotation = Quaternion.identity;
                current.scale = Vector3.one;
            }

            Entry previous;
            bool had = hostLastSent.TryGetValue(key, out previous);
            if (had && !full && SameEntry(previous, current))
            {
                return;
            }

            pendingSend.Add(current);
            hostLastSent[key] = current;
        }

        private static bool SendChunk(NetworkManager manager, bool full, int revision,
            List<Entry> entries, int start, int count)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
            {
                return false;
            }

            try
            {
                using (FastBufferWriter writer = new FastBufferWriter(64 + count * 56, Allocator.Temp))
                {
                    writer.WriteValueSafe(revision);
                    writer.WriteValueSafe(full);
                    writer.WriteValueSafe(count);
                    for (int i = 0; i < count; i++)
                    {
                        Entry entry = entries[start + i];
                        byte flags = 0;
                        if (entry.active)
                        {
                            flags |= FlagActive;
                        }

                        if (entry.hasTransform)
                        {
                            flags |= FlagTransform;
                        }

                        writer.WriteValueSafe(entry.key);
                        writer.WriteValueSafe(flags);
                        if (entry.hasTransform)
                        {
                            writer.WriteValueSafe(entry.position.x);
                            writer.WriteValueSafe(entry.position.y);
                            writer.WriteValueSafe(entry.position.z);
                            writer.WriteValueSafe(entry.rotation.x);
                            writer.WriteValueSafe(entry.rotation.y);
                            writer.WriteValueSafe(entry.rotation.z);
                            writer.WriteValueSafe(entry.rotation.w);
                            writer.WriteValueSafe(entry.scale.x);
                            writer.WriteValueSafe(entry.scale.y);
                            writer.WriteValueSafe(entry.scale.z);
                        }
                    }

                    messaging.SendNamedMessageToAll(
                        BpfNetMessage.SceneMirror, writer, BpfNetSend.ReliableState);
                }

                return true;
            }
            catch (System.Exception e)
            {
                nextHostLogTime = 0f;
                BpfNetLog.Warning(LogTag, "send_failed", e.Message);
                return false;
            }
        }

        // ------------------------------------------------------------ Identity

        private static ulong ComputeKey(ulong parentKey, string name, int siblingIndex)
        {
            unchecked
            {
                ulong hash = 1469598103934665603UL;
                hash ^= parentKey;
                hash *= 1099511628211UL;
                if (!string.IsNullOrEmpty(name))
                {
                    for (int i = 0; i < name.Length; i++)
                    {
                        hash ^= name[i];
                        hash *= 1099511628211UL;
                    }
                }

                hash ^= (ulong)(uint)siblingIndex;
                hash *= 1099511628211UL;
                return hash;
            }
        }

        private static bool TryComputeTransformKey(Transform transform, out ulong key)
        {
            key = 0UL;
            if (transform == null)
            {
                return false;
            }

            keyChain.Clear();
            Transform current = transform;
            while (current != null)
            {
                keyChain.Add(current);
                current = current.parent;
            }

            ulong parentKey = 0UL;
            for (int i = keyChain.Count - 1; i >= 0; i--)
            {
                Transform node = keyChain[i];
                parentKey = ComputeKey(parentKey, node.name, node.GetSiblingIndex());
            }

            key = parentKey;
            return true;
        }

        private static bool SameEntry(Entry left, Entry right)
        {
            if (left.active != right.active || left.hasTransform != right.hasTransform)
            {
                return false;
            }

            if (!left.hasTransform)
            {
                return true;
            }

            if ((left.position - right.position).sqrMagnitude > PositionEpsilonSqr)
            {
                return false;
            }

            if ((left.scale - right.scale).sqrMagnitude > ScaleEpsilonSqr)
            {
                return false;
            }

            return Quaternion.Dot(left.rotation, right.rotation) >= RotationDotEpsilon;
        }

        // ------------------------------------------------------------ Client

        /// <summary>客户端接收 Host 下发的场景镜像并直接套用/缓存。</summary>
        public static void HandleMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsServer)
            {
                return; // Host 自己不需要套用自己的回声。
            }

            int revision;
            bool full;
            int count;
            reader.ReadValueSafe(out revision);
            reader.ReadValueSafe(out full);
            reader.ReadValueSafe(out count);
            if (count <= 0 || count > 512)
            {
                return;
            }

            Scene scene = SceneManager.GetActiveScene();
            if (manager == null || !manager.IsListening || !scene.IsValid() ||
                scene.name != BusinessSceneName)
            {
                return;
            }

            EnsureClientIndex(scene);
            int applied = 0;
            int unresolved = 0;
            for (int i = 0; i < count; i++)
            {
                ulong key;
                byte flags;
                reader.ReadValueSafe(out key);
                reader.ReadValueSafe(out flags);

                Entry entry = default;
                entry.key = key;
                entry.active = (flags & FlagActive) != 0;
                entry.hasTransform = (flags & FlagTransform) != 0;
                if (entry.hasTransform)
                {
                    reader.ReadValueSafe(out entry.position.x);
                    reader.ReadValueSafe(out entry.position.y);
                    reader.ReadValueSafe(out entry.position.z);
                    reader.ReadValueSafe(out entry.rotation.x);
                    reader.ReadValueSafe(out entry.rotation.y);
                    reader.ReadValueSafe(out entry.rotation.z);
                    reader.ReadValueSafe(out entry.rotation.w);
                    reader.ReadValueSafe(out entry.scale.x);
                    reader.ReadValueSafe(out entry.scale.y);
                    reader.ReadValueSafe(out entry.scale.z);
                }

                clientLatest[key] = entry;
                Transform target;
                if (clientIndex.TryGetValue(key, out target) && target != null)
                {
                    Apply(entry, target);
                    applied++;
                }
                else
                {
                    unresolved++;
                }
            }

            float now = Time.unscaledTime;
            if (now >= nextClientLogTime)
            {
                nextClientLogTime = now + 3f;
                BpfNetLog.Info(LogTag, "client_applied",
                    "场景镜像已套用 full=" + full + " applied=" + applied + "/" + count
                    + " unresolved=" + unresolved + " cached=" + clientLatest.Count
                    + " rev=" + revision);
            }
        }

        /// <summary>客户端每帧调用：把被本地脚本改回去的物体重新拉回 Host 状态。</summary>
        public static void ClientTick()
        {
            if (clientLatest.Count == 0)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < nextClientReapplyTime)
            {
                return;
            }

            nextClientReapplyTime = now + ClientReapplyInterval;

            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || scene.name != BusinessSceneName)
            {
                return;
            }

            EnsureClientIndex(scene);
            int fixedCount = 0;
            foreach (KeyValuePair<ulong, Entry> pair in clientLatest)
            {
                Entry entry = pair.Value;
                Transform target;
                if (!clientIndex.TryGetValue(pair.Key, out target) || target == null)
                {
                    continue;
                }

                if (!NeedsApply(entry, target))
                {
                    continue;
                }

                Apply(entry, target);
                fixedCount++;
            }

            if (fixedCount > 0 && now >= nextClientLogTime)
            {
                nextClientLogTime = now + 3f;
                BpfNetLog.Info(LogTag, "client_reapply",
                    "场景镜像纠正本地漂移 objects=" + fixedCount + " cached=" + clientLatest.Count);
            }
        }

        private static void EnsureClientIndex(Scene scene)
        {
            if (clientIndex != null && clientIndexSceneHandle == scene.handle)
            {
                return;
            }

            if (clientIndex == null)
            {
                clientIndex = new Dictionary<ulong, Transform>(24576);
            }
            else
            {
                clientIndex.Clear();
            }

            clientIndexSceneHandle = scene.handle;
            GameObject[] roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                GameObject root = roots[i];
                if (root != null)
                {
                    IndexClientTree(root.transform, 0UL);
                }
            }
        }

        private static void IndexClientTree(Transform transform, ulong parentKey)
        {
            ulong key = ComputeKey(parentKey, transform.name, transform.GetSiblingIndex());
            if (!clientIndex.ContainsKey(key))
            {
                clientIndex.Add(key, transform);
            }

            for (int i = 0; i < transform.childCount; i++)
            {
                Transform child = transform.GetChild(i);
                if (child != null)
                {
                    IndexClientTree(child, key);
                }
            }
        }

        private static bool NeedsApply(Entry entry, Transform target)
        {
            if (target.gameObject.activeSelf != entry.active)
            {
                return true;
            }

            if (!entry.hasTransform)
            {
                return false;
            }

            BpfInteractiveObject interactive = target.GetComponent<BpfInteractiveObject>();
            if (interactive != null && interactive.LocalHeld)
            {
                return false;
            }

            if ((target.localPosition - entry.position).sqrMagnitude > PositionEpsilonSqr)
            {
                return true;
            }

            if ((target.localScale - entry.scale).sqrMagnitude > ScaleEpsilonSqr)
            {
                return true;
            }

            return Quaternion.Dot(target.localRotation, entry.rotation) < RotationDotEpsilon;
        }

        private static void Apply(Entry entry, Transform target)
        {
            if (target == null)
            {
                return;
            }

            if (target.gameObject.activeSelf != entry.active)
            {
                target.gameObject.SetActive(entry.active);
            }

            if (!entry.hasTransform)
            {
                return;
            }

            // 本地正在抓取的物体由交互位姿通道驱动，镜像不覆盖它的 transform，避免抖动。
            BpfInteractiveObject interactive = target.GetComponent<BpfInteractiveObject>();
            if (interactive != null && interactive.LocalHeld)
            {
                return;
            }

            if ((target.localPosition - entry.position).sqrMagnitude > PositionEpsilonSqr)
            {
                target.localPosition = entry.position;
            }

            if ((target.localScale - entry.scale).sqrMagnitude > ScaleEpsilonSqr)
            {
                target.localScale = entry.scale;
            }

            if (Quaternion.Dot(target.localRotation, entry.rotation) < RotationDotEpsilon)
            {
                target.localRotation = entry.rotation;
            }
        }
    }
}
