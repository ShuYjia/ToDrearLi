using MixedReality.Toolkit.SpatialManipulation;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 抓取物运行时注册表（阶段 4）。
    ///
    /// 职责：
    ///   - 维护 BpfObjectId → BpfInteractiveObject 的运行时映射（消息路由用）；
    ///   - 场景加载后扫描带 ObjectManipulator 的物体自动挂载组件
    ///     （场景文件零改动，运行为期装配）；
    ///   - Host 侧断线释放：某客户端掉线时释放它占用的物体并广播；
    ///   - 晚加入补齐：把各抓取物当前位姿/占用一次性发给新客户端。
    /// </summary>
    public static class BpfInteractiveRegistry
    {
        private const string LogTag = "Bpf|InteractiveRegistry";

        private static readonly Dictionary<BpfObjectId, BpfInteractiveObject> Objects =
            new Dictionary<BpfObjectId, BpfInteractiveObject>();

        public static int Count => Objects.Count;

        public static void Register(BpfInteractiveObject obj)
        {
            if (obj == null)
            {
                return;
            }

            Objects[obj.Id] = obj;
        }

        public static void Unregister(BpfInteractiveObject obj)
        {
            if (obj == null)
            {
                return;
            }

            BpfInteractiveObject current;
            if (Objects.TryGetValue(obj.Id, out current) && current == obj)
            {
                Objects.Remove(obj.Id);
            }
        }

        public static BpfInteractiveObject Find(BpfObjectId id)
        {
            BpfInteractiveObject obj;
            Objects.TryGetValue(id, out obj);
            return obj;
        }

        public static List<BpfInteractiveObject> SnapshotObjects()
        {
            List<BpfInteractiveObject> list = new List<BpfInteractiveObject>(Objects.Count);
            foreach (KeyValuePair<BpfObjectId, BpfInteractiveObject> pair in Objects)
            {
                if (pair.Value != null)
                {
                    list.Add(pair.Value);
                }
            }

            return list;
        }

        public static void ApplyRemotePose(BpfInteractivePosePayload payload)
        {
            ApplyRemotePose(payload, false);
        }

        public static void ApplyRemotePose(BpfInteractivePosePayload payload, bool hardAlign)
        {
            BpfInteractiveObject obj = Find(payload.id);
            if (obj != null)
            {
                obj.FeedRemotePose(payload, hardAlign);
            }
        }

        public static void ApplyResult(BpfObjectId id, bool granted, bool held, ulong ownerClientId)
        {
            BpfInteractiveObject obj = Find(id);
            if (obj != null)
            {
                obj.ApplyResult(granted, held, ownerClientId);
            }
        }

        public static void ApplyResult(BpfInteractiveResultPayload payload)
        {
            BpfInteractiveObject obj = Find(payload.id);
            if (obj != null)
            {
                obj.ApplyResult(payload.granted, payload.held, payload.ownerClientId, payload.locked);
            }
        }

        public static bool ApplySnapshotItems(List<BpfInteractiveSnapshotItem> items)
        {
            if (items == null)
            {
                return true;
            }

            int missing = 0;
            for (int i = 0; i < items.Count; i++)
            {
                BpfInteractiveSnapshotItem item = items[i];
                BpfInteractiveObject obj = Find(item.id);
                if (obj == null)
                {
                    missing++;
                    BpfNetLog.Warning(LogTag, "snapshot_interactive_missing",
                        "快照抓取物本地缺失，已跳过：" + item.id);
                    continue;
                }

                BpfSessionTransform sessionTransform = BpfSessionCalibration.LocalTransform;
                Vector3 rawPosition = new Vector3(item.posX, item.posY, item.posZ);
                Quaternion rawRotation = new Quaternion(item.rotX, item.rotY, item.rotZ,
                    item.rotW).normalized;
                Vector3 position = sessionTransform.valid
                    ? sessionTransform.ApplyInverseToPosition(rawPosition)
                    : rawPosition;
                Quaternion rotation = sessionTransform.valid
                    ? sessionTransform.ApplyInverseToRotation(rawRotation)
                    : rawRotation;
                obj.ApplyHostStreamPose(position, rotation);
                bool locked = (item.flags & BpfInteractivePoseFlags.Locked) != 0;
                obj.SetLocked(locked);
                obj.ApplyResult(true, item.held, item.ownerClientId, locked);
            }

            if (missing > 0)
            {
                BpfNetLog.Info(LogTag, "snapshot_interactive_missing_summary",
                    "快照抓取物缺失 " + missing + "/" + items.Count + " 项，其余已应用");
            }

            return true;
        }

        public static void ResetSessionState()
        {
            foreach (KeyValuePair<BpfObjectId, BpfInteractiveObject> pair in Objects)
            {
                if (pair.Value != null)
                {
                    pair.Value.ResetSessionState();
                }
            }
        }

        /// <summary>
        /// 运行时生成的可抓取物（06 货架装配等）在 AddComponent&lt;ObjectManipulator&gt;
        /// 之后调用：补挂 BpfInteractiveObject 并进入注册表。
        /// 场景加载时的 ScanActiveScene 只在切场景那一刻扫一次，看不到运行期生成物。
        /// </summary>
        public static void EnsureRuntimeRegistration(GameObject target, ulong runtimeInstanceId = 0)
        {
            if (!Application.isPlaying || target == null)
            {
                return;
            }

            if (target.GetComponent<ObjectManipulator>() == null)
            {
                return; // 没有抓取能力的物体不进抓取注册表
            }

            if (runtimeInstanceId != 0)
            {
                BpfObjectIds.RegisterRuntimeId(target.transform, runtimeInstanceId);
            }

            if (target.GetComponent<BpfInteractiveObject>() == null)
            {
                target.AddComponent<BpfInteractiveObject>();
            }
        }

        /// <summary>
        /// 扫描当前场景：先按名字分组算出每个可抓取物的稳定 ID 表，再给带
        /// ObjectManipulator 且没有 BpfInteractiveObject 的物体自动挂载。
        /// 包含未激活物体（业务脚本可能稍后激活）。
        ///
        /// ID 表必须在挂载组件之前建好：BpfInteractiveObject.Awake 会直接取表里的
        /// 结果，挂载之后再建表的话，同名对象会先按名字注册、之后表又变了，两端就不一致。
        /// </summary>
        public static void ScanActiveScene()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            ObjectManipulator[] manipulators = Object.FindObjectsOfType<ObjectManipulator>(true);
            List<Transform> targets = new List<Transform>(manipulators != null ? manipulators.Length : 0);
            if (manipulators != null)
            {
                foreach (ObjectManipulator manipulator in manipulators)
                {
                    if (manipulator != null)
                    {
                        // 表要包含所有可抓取物（含已挂过组件的），否则名字分组会漏。
                        targets.Add(manipulator.transform);
                    }
                }
            }

            BpfObjectIds.BuildSceneMap(targets);

            int attached = 0;
            foreach (ObjectManipulator manipulator in manipulators)
            {
                if (manipulator == null)
                {
                    continue;
                }

                GameObject go = manipulator.gameObject;
                if (go.GetComponent<BpfInteractiveObject>() != null)
                {
                    continue;
                }

                go.AddComponent<BpfInteractiveObject>();
                attached++;
            }

            if (attached > 0)
            {
                BpfNetLog.Info(LogTag, "scene_scanned",
                    "已为 " + attached + " 个抓取物自动挂载联机组件（共注册 " + Count
                    + " 个，ID 表版本 " + BpfObjectIds.SceneMapVersion + "）");
            }
        }

        /// <summary>
        /// 快照应用/切题后补挂运行期新产生或新激活的抓取物（不重建场景 ID 表，避免已注册 ID 漂移）。
        /// </summary>
        public static void RescanActiveSceneObjects()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            ObjectManipulator[] manipulators = Object.FindObjectsOfType<ObjectManipulator>(true);
            if (manipulators == null)
            {
                return;
            }

            int attached = 0;
            for (int i = 0; i < manipulators.Length; i++)
            {
                ObjectManipulator manipulator = manipulators[i];
                if (manipulator == null)
                {
                    continue;
                }

                GameObject go = manipulator.gameObject;
                if (go.GetComponent<BpfInteractiveObject>() != null)
                {
                    continue;
                }

                go.AddComponent<BpfInteractiveObject>();
                attached++;
            }

            if (attached > 0)
            {
                BpfNetLog.Info(LogTag, "scene_rescanned",
                    "已补挂 " + attached + " 个抓取物联机组件（共注册 " + Count + " 个）");
            }
        }

        /// <summary>
        /// Host 侧断线释放：某个客户端掉线时，释放它占用的所有抓取物并广播。
        /// 非 Host 上为空操作（占用表本来就是 Host 权威数据的镜像）。
        /// </summary>
        public static void ReleaseByOwner(ulong clientId)
        {
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.ReleaseClientOwnership(clientId);
            }
        }

        /// <summary>兼容旧调用：交给统一运行时发起完整快照，不再单独群发抓取物快照。</summary>
        public static void SendSnapshotTo(ulong clientId)
        {
            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.SendFullSnapshotTo(clientId);
            }
        }

        public static void SendSnapshotPart(ulong clientId, int epoch, string snapshotId, int version,
            int partIndex, int partCount, List<BpfInteractiveSnapshotItem> items, int start, int count)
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
                    writer.WriteValueSafe(count);
                    writer.WriteValueSafe(epoch);
                    writer.WriteValueSafe(BpfCollabText.To64(snapshotId));
                    writer.WriteValueSafe(version);
                    writer.WriteValueSafe(partIndex);
                    writer.WriteValueSafe(partCount);
                    for (int i = 0; i < count; i++)
                    {
                        writer.WriteNetworkSerializable(items[start + i]);
                    }

                    manager.CustomMessagingManager.SendNamedMessage(BpfNetMessage.InteractiveSnapshot,
                        clientId, writer, BpfNetSend.ReliableState);
                }
            }
            catch (System.Exception e)
            {
                BpfNetLog.Warning(LogTag, "snapshot_send_failed", e.Message);
            }
        }

        /// <summary>Client 收到抓取物快照分片：统一交给运行时暂存，快照事务提交后原子应用。</summary>
        public static void HandleInteractiveSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out int count);
            reader.ReadValueSafe(out int epoch);
            reader.ReadValueSafe(out FixedString64Bytes snapshotId);
            reader.ReadValueSafe(out int version);
            reader.ReadValueSafe(out int partIndex);
            reader.ReadValueSafe(out int partCount);
            List<BpfInteractiveSnapshotItem> items = new List<BpfInteractiveSnapshotItem>(
                Mathf.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                reader.ReadNetworkSerializable(out BpfInteractiveSnapshotItem item);
                items.Add(item);
            }

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            if (runtime != null)
            {
                runtime.HandleInteractiveSnapshotSection(epoch, snapshotId.ToString(), version,
                    partIndex, partCount, items);
            }
        }
    }
}
