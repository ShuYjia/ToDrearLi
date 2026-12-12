using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 业务对象的稳定标识：场景名 + 对象名 + 可选的层级路径。
    ///
    /// 业务侧点击分发本来就是按对象名前缀（"A.xxx" / "S.xxx" / "Exam.xxx"），
    /// 所以名字仍是主键。但 03 场景里存在同一名字的多个可抓取物
    /// （静态扫描出 141 个可抓取物、20 个重名名字、22 个多余实例），
    /// 只靠 scene+name 会让它们共用一条占用/位姿记录。
    ///
    /// 因此新增 <see cref="path"/>：只在「同名且确实有多个可抓取物」时才填完整
    /// 层级路径，其余对象保持空串，身份语义与改造前一致。路径由场景结构决定，
    /// Host 与 Client 加载同一场景会算出同一个值，不做任何运行时随机或序号。
    /// </summary>
    public struct BpfObjectId : INetworkSerializable, IEquatable<BpfObjectId>
    {
        public FixedString64Bytes sceneName;
        public FixedString64Bytes objectName;

        /// <summary>同名消歧用的完整层级路径；无冲突对象为空串。</summary>
        public FixedString512Bytes path;

        /// <summary>Host 分配的运行时实例身份；静态场景对象为 0。</summary>
        public ulong runtimeInstanceId;

        public BpfObjectId(string scene, string obj) : this(scene, obj, null, 0)
        {
        }

        public BpfObjectId(string scene, string obj, string hierarchyPath)
            : this(scene, obj, hierarchyPath, 0)
        {
        }

        public BpfObjectId(string scene, string obj, string hierarchyPath, ulong instanceId)
        {
            sceneName = new FixedString64Bytes(scene ?? string.Empty);
            objectName = new FixedString64Bytes(obj ?? string.Empty);
            path = new FixedString512Bytes(hierarchyPath ?? string.Empty);
            runtimeInstanceId = instanceId;
        }

        /// <summary>是否带层级路径（即该名字在场景里不唯一）。</summary>
        public bool HasPath => path.Length > 0;

        public bool IsEmpty => objectName.Length == 0;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref sceneName);
            serializer.SerializeValue(ref objectName);
            // 读写顺序必须与字段声明顺序一致，两端任一侧增删字段都要提升协议版本。
            serializer.SerializeValue(ref path);
            serializer.SerializeValue(ref runtimeInstanceId);
        }

        public bool Equals(BpfObjectId other)
        {
            return sceneName.Equals(other.sceneName)
                && objectName.Equals(other.objectName)
                && path.Equals(other.path)
                && runtimeInstanceId == other.runtimeInstanceId;
        }

        public override bool Equals(object obj)
        {
            return obj is BpfObjectId other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + sceneName.GetHashCode();
                hash = hash * 31 + objectName.GetHashCode();
                hash = hash * 31 + path.GetHashCode();
                hash = hash * 31 + runtimeInstanceId.GetHashCode();
                return hash;
            }
        }

        public override string ToString()
        {
            string head = sceneName.ToString() + "/" + objectName.ToString();
            if (runtimeInstanceId != 0)
            {
                return head + "#" + runtimeInstanceId;
            }

            return path.Length > 0 ? head + "@" + path.ToString() : head;
        }
    }

    /// <summary>
    /// 运行时对象 ID 工厂：所有网络端点（抓取请求、仲裁、位姿、释放、断线清理、
    /// 晚加入快照、客户端查找）都必须通过它取 ID，避免一部分代码用名字、
    /// 另一部分用层级路径的混用。
    ///
    /// 场景加载时 <see cref="BuildSceneMap"/> 预计算一次：按名字分组，只有
    /// 一个名字对应多个可抓取物时才把完整层级路径写进 ID。两端加载同一场景
    /// 得到同一张表，因此同一对象在 Host 与 Client 上的 ID 逐字段相同。
    ///
    /// 运行期生成物（06 货架装配的取出件等）不在场景表里，沿用 scene+name，
    /// 与改造前一致；它们只由 Host 本地实例化，不存在跨端匹配问题。
    /// </summary>
    public static class BpfObjectIds
    {
        private const string LogTag = "Bpf|ObjectIds";

        private static readonly Dictionary<Transform, BpfObjectId> SceneIds =
            new Dictionary<Transform, BpfObjectId>();
        private static readonly Dictionary<Transform, ulong> RuntimeIds =
            new Dictionary<Transform, ulong>();

        /// <summary>场景表版本号，便于诊断一次会话内是否重建过。</summary>
        public static int SceneMapVersion { get; private set; }

        /// <summary>
        /// 预计算场景内可抓取物的 ID 表。同一名字有多个对象时才填层级路径；
        /// 若层级路径仍然撞车（理论上不应发生），退化为兄弟序号路径并记录告警，
        /// 保证不会把两个不同物体静默映射到同一个 ID。
        /// </summary>
        public static void BuildSceneMap(IList<Transform> targets)
        {
            SceneIds.Clear();
            SceneMapVersion++;

            if (targets == null || targets.Count == 0)
            {
                return;
            }

            Dictionary<string, List<Transform>> groups =
                new Dictionary<string, List<Transform>>();
            foreach (Transform target in targets)
            {
                if (target == null)
                {
                    continue;
                }

                List<Transform> bucket;
                if (!groups.TryGetValue(target.name, out bucket))
                {
                    bucket = new List<Transform>();
                    groups.Add(target.name, bucket);
                }

                bucket.Add(target);
            }

            HashSet<BpfObjectId> taken = new HashSet<BpfObjectId>();
            foreach (KeyValuePair<string, List<Transform>> group in groups)
            {
                bool duplicated = group.Value.Count > 1;
                string scene = group.Value[0].gameObject.scene.name;

                foreach (Transform target in group.Value)
                {
                    string path = duplicated ? BpfStepAuthority.BuildPath(target) : string.Empty;
                    BpfObjectId id = new BpfObjectId(scene, target.name, path);

                    if (!taken.Add(id))
                    {
                        string indexed = BuildSiblingIndexPath(target);
                        BpfNetLog.Warning(LogTag, "scene_id_collision",
                            "同名对象层级路径仍冲突，改用兄弟序号路径：" + target.name
                            + " path=" + path + " indexed=" + indexed);
                        id = new BpfObjectId(scene, target.name, indexed);
                        taken.Add(id);
                    }

                    SceneIds[target] = id;
                }
            }
        }

        /// <summary>
        /// Registers an explicit Host-issued identity before BpfInteractiveObject is
        /// added. Dynamic instances must never infer identity from a duplicate name.
        /// </summary>
        public static void RegisterRuntimeId(Transform target, ulong instanceId)
        {
            if (target == null || instanceId == 0)
            {
                return;
            }

            RuntimeIds[target] = instanceId;
        }

        public static void UnregisterRuntimeId(Transform target)
        {
            if (target != null)
            {
                RuntimeIds.Remove(target);
            }
        }

        /// <summary>取对象 ID：运行时 Host ID 优先，其次静态场景表，最后兼容旧回退。</summary>
        public static BpfObjectId For(Transform target)
        {
            if (target == null)
            {
                return default;
            }

            if (RuntimeIds.TryGetValue(target, out ulong runtimeId))
            {
                return new BpfObjectId(
                    target.gameObject.scene.name, target.name, null, runtimeId);
            }

            BpfObjectId id;
            if (SceneIds.TryGetValue(target, out id))
            {
                return id;
            }

            return new BpfObjectId(target.gameObject.scene.name, target.name);
        }

        public static BpfObjectId For(GameObject target)
        {
            return target == null ? default : For(target.transform);
        }

        /// <summary>
        /// 取对象 ID，并用业务侧传入的场景名兜底（业务分发按名字分派时会带场景名）。
        ///
        /// 场景表命中时一律以表里的结果为准，不接受覆盖：同一个物体只能有一个身份，
        /// 否则抓取占用与位姿消息会按两个不同的键各存一份。
        /// </summary>
        public static BpfObjectId For(GameObject target, string sceneOverride)
        {
            if (target == null)
            {
                return default;
            }

            if (RuntimeIds.TryGetValue(target.transform, out ulong runtimeId))
            {
                return new BpfObjectId(
                    target.scene.name, target.name, null, runtimeId);
            }

            BpfObjectId id;
            if (SceneIds.TryGetValue(target.transform, out id))
            {
                return id;
            }

            string scene = string.IsNullOrEmpty(sceneOverride)
                ? target.gameObject.scene.name
                : sceneOverride;
            return new BpfObjectId(scene, target.name);
        }

        private static string BuildSiblingIndexPath(Transform value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            for (Transform current = value; current != null; current = current.parent)
            {
                builder.Insert(0, current.GetSiblingIndex().ToString());
                if (current.parent != null)
                {
                    builder.Insert(0, "/");
                }
            }

            return builder.ToString();
        }
    }

    /// <summary>业务对象在 Host 侧的状态（用于点击仲裁与晚加入快照）。</summary>
    public struct BpfObjectState : INetworkSerializable
    {
        public BpfObjectId id;
        public bool used;
        public ulong ownerClientId;
        public int value;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref id);
            serializer.SerializeValue(ref used);
            serializer.SerializeValue(ref ownerClientId);
            serializer.SerializeValue(ref value);
        }
    }
}
