using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Bpf.Networking
{
    /// <summary>
    /// 协议 v6 离散权威状态哈希：题目 + 模块状态 + 占用表。
    /// 连续位姿与绘制预览不参与哈希，由每物体序号和最终帧保证顺序。
    /// </summary>
    public static class BpfSyncHash
    {
        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        public static ulong Compute(int stateVersion, BpfTopicSnapshot topic,
            IList<BpfModuleStateRecord> modules,
            IEnumerable<KeyValuePair<string, ulong>> claims,
            IList<BpfObjectState> objectStates)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append(stateVersion.ToString(CultureInfo.InvariantCulture));
            AppendField(sb, topic.nodeName ?? string.Empty);
            AppendField(sb, topic.topicName ?? string.Empty);
            sb.Append(topic.stepIndex.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.haveScore.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.errorNum.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.isSubmit ? '1' : '0').Append('|');
            AppendField(sb, topic.selection ?? string.Empty);
            AppendField(sb, topic.formValues ?? string.Empty);
            AppendField(sb, topic.specialState ?? string.Empty);

            List<BpfModuleStateRecord> sortedModules = new List<BpfModuleStateRecord>();
            if (modules != null)
            {
                for (int i = 0; i < modules.Count; i++)
                {
                    sortedModules.Add(modules[i]);
                }
            }

            sortedModules.Sort((a, b) => string.CompareOrdinal(
                BpfCollaborationAuthority.ModuleStateKey(a.nodeName, a.moduleKey),
                BpfCollaborationAuthority.ModuleStateKey(b.nodeName, b.moduleKey)));
            sb.Append("m|");
            for (int i = 0; i < sortedModules.Count; i++)
            {
                BpfModuleStateRecord record = sortedModules[i];
                AppendField(sb, BpfCollaborationAuthority.ModuleStateKey(record.nodeName, record.moduleKey));
                AppendField(sb, record.stateJson ?? string.Empty);
            }

            List<KeyValuePair<string, ulong>> sortedClaims = new List<KeyValuePair<string, ulong>>();
            if (claims != null)
            {
                foreach (KeyValuePair<string, ulong> pair in claims)
                {
                    sortedClaims.Add(pair);
                }
            }

            sortedClaims.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            sb.Append("c|");
            for (int i = 0; i < sortedClaims.Count; i++)
            {
                AppendField(sb, sortedClaims[i].Key ?? string.Empty);
                sb.Append(sortedClaims[i].Value.ToString(CultureInfo.InvariantCulture)).Append('|');
            }

            List<BpfObjectState> sortedStates = new List<BpfObjectState>();
            if (objectStates != null)
            {
                for (int i = 0; i < objectStates.Count; i++)
                {
                    sortedStates.Add(objectStates[i]);
                }
            }

            sortedStates.Sort((a, b) => string.CompareOrdinal(a.id.ToString(), b.id.ToString()));
            sb.Append("o|");
            for (int i = 0; i < sortedStates.Count; i++)
            {
                BpfObjectState state = sortedStates[i];
                if (!state.used)
                {
                    continue;
                }

                AppendField(sb, state.id.ToString());
                sb.Append('1').Append('|');
                sb.Append(state.ownerClientId.ToString(CultureInfo.InvariantCulture)).Append('|');
            }

            return Hash(sb.ToString());
        }

        /// <summary>
        /// 协议 v6 运行时统一哈希：stateVersion + 题目 + 规范化模块状态 + 规范化占用对象。
        /// 占用信息只从对象状态（used/ownerClientId）派生，不再单独混入 claims。
        /// </summary>
        public static ulong ComputeNormalized(int stateVersion, BpfTopicSnapshot topic,
            IList<BpfModuleStateRecord> modules, IEnumerable<BpfObjectState> objectStates)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append(stateVersion.ToString(CultureInfo.InvariantCulture));
            AppendField(sb, topic.nodeName ?? string.Empty);
            AppendField(sb, topic.topicName ?? string.Empty);
            sb.Append(topic.stepIndex.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.haveScore.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.errorNum.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(topic.isSubmit ? '1' : '0').Append('|');
            AppendField(sb, topic.selection ?? string.Empty);
            AppendField(sb, topic.formValues ?? string.Empty);
            AppendField(sb, topic.specialState ?? string.Empty);

            List<BpfModuleStateRecord> sortedModules = new List<BpfModuleStateRecord>();
            if (modules != null)
            {
                for (int i = 0; i < modules.Count; i++)
                {
                    sortedModules.Add(modules[i]);
                }
            }

            sortedModules.Sort((a, b) => string.CompareOrdinal(
                BpfCollaborationAuthority.ModuleStateKey(a.nodeName, a.moduleKey),
                BpfCollaborationAuthority.ModuleStateKey(b.nodeName, b.moduleKey)));
            sb.Append("m|");
            for (int i = 0; i < sortedModules.Count; i++)
            {
                BpfModuleStateRecord record = sortedModules[i];
                AppendField(sb, BpfCollaborationAuthority.ModuleStateKey(record.nodeName, record.moduleKey));
                AppendField(sb, BpfCollabJson.NormalizeState(record.stateJson));
            }

            Dictionary<string, BpfObjectState> merged = new Dictionary<string, BpfObjectState>(StringComparer.Ordinal);
            if (objectStates != null)
            {
                foreach (BpfObjectState state in objectStates)
                {
                    string key = state.id.ToString();
                    BpfObjectState current;
                    if (merged.TryGetValue(key, out current))
                    {
                        current.used = current.used || state.used;
                        if (current.ownerClientId == 0)
                        {
                            current.ownerClientId = state.ownerClientId;
                        }

                        merged[key] = current;
                    }
                    else
                    {
                        merged[key] = state;
                    }
                }
            }

            List<string> keys = new List<string>(merged.Keys);
            keys.Sort(StringComparer.Ordinal);
            sb.Append("o|");
            for (int i = 0; i < keys.Count; i++)
            {
                BpfObjectState state = merged[keys[i]];
                if (!state.used)
                {
                    continue;
                }

                AppendField(sb, keys[i]);
                sb.Append('1').Append('|');
                sb.Append(state.ownerClientId.ToString(CultureInfo.InvariantCulture)).Append('|');
            }

            return Hash(sb.ToString());
        }

        public static ulong Hash(string canonical)
        {
            ulong hash = FnvOffset;
            if (string.IsNullOrEmpty(canonical))
            {
                return hash;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(canonical);
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= FnvPrime;
            }

            return hash;
        }

        private static void AppendField(StringBuilder sb, string value)
        {
            string text = value ?? string.Empty;
            sb.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text).Append('|');
        }
    }

    /// <summary>
    /// 连续物体位姿通道的纯逻辑序号表：Host 侧分配权威序号并校验占用者，
    /// Client 侧过滤旧包、锁定后普通位姿与跨会话包。
    /// </summary>
    public sealed class BpfContinuousChannelTable
    {
        public sealed class ChannelState
        {
            public int epoch;
            public uint authoritySeq;
            public uint lastAppliedSeq;
            public uint lastOwnerSeq;
            public ulong ownerClientId;
            public float lastOwnerTime;
            public bool lastHeld;
            public bool locked;
        }

        private readonly Dictionary<string, ChannelState> channels =
            new Dictionary<string, ChannelState>(StringComparer.Ordinal);

        public int Count => channels.Count;

        public void Reset()
        {
            channels.Clear();
        }

        public bool TryGet(string key, out ChannelState state)
        {
            return channels.TryGetValue(key ?? string.Empty, out state);
        }

        public uint NextHostPose(string key, int epoch, ulong ownerClientId, float now, bool held,
            out bool changed)
        {
            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch)
            {
                state.epoch = epoch;
                state.authoritySeq = 0;
                state.lastOwnerSeq = 0;
                state.lastAppliedSeq = 0;
                state.locked = false;
            }

            changed = state.ownerClientId != ownerClientId || state.lastHeld != held ||
                state.authoritySeq == 0;
            state.ownerClientId = ownerClientId;
            state.lastOwnerTime = now;
            state.lastHeld = held;
            state.authoritySeq++;
            if (state.authoritySeq == 0)
            {
                state.authoritySeq = 1;
            }

            return state.authoritySeq;
        }

        public bool TryAcceptOwnerCandidate(string key, ulong sender, ulong currentOwner, uint ownerSeq,
            int epoch, float now, out uint authoritySeq)
        {
            authoritySeq = 0;
            if (currentOwner == 0 || sender != currentOwner)
            {
                return false;
            }

            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch || state.locked)
            {
                return false;
            }

            if (ownerSeq == 0 || ownerSeq <= state.lastOwnerSeq)
            {
                return false;
            }

            state.lastOwnerSeq = ownerSeq;
            state.ownerClientId = sender;
            state.lastOwnerTime = now;
            state.lastHeld = true;
            state.authoritySeq++;
            if (state.authoritySeq == 0)
            {
                state.authoritySeq = 1;
            }

            authoritySeq = state.authoritySeq;
            return true;
        }

        public void TrackClaimOwner(string key, int epoch, ulong ownerClientId, float now)
        {
            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch)
            {
                state.epoch = epoch;
                state.authoritySeq = 0;
                state.lastOwnerSeq = 0;
                state.lastAppliedSeq = 0;
                state.locked = false;
            }

            state.ownerClientId = ownerClientId;
            state.lastOwnerTime = now;
            state.lastHeld = ownerClientId != 0;
        }

        public bool TryExpireOwner(string key, float now, float timeoutSeconds, out ulong expiredOwner)
        {
            expiredOwner = 0;
            ChannelState state;
            if (!channels.TryGetValue(key ?? string.Empty, out state) || state.locked ||
                state.ownerClientId == 0)
            {
                return false;
            }

            if (now - state.lastOwnerTime < timeoutSeconds)
            {
                return false;
            }

            expiredOwner = state.ownerClientId;
            state.ownerClientId = 0;
            state.lastHeld = false;
            state.authoritySeq++;
            if (state.authoritySeq == 0)
            {
                state.authoritySeq = 1;
            }

            return true;
        }

        public bool TryAcceptRemotePose(string key, int epoch, uint seq, bool isFinal, bool locked,
            out bool hardAlign)
        {
            hardAlign = false;
            if (seq == 0)
            {
                return false;
            }

            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch)
            {
                if (epoch < state.epoch)
                {
                    return false;
                }

                state.epoch = epoch;
                state.authoritySeq = seq;
                state.lastAppliedSeq = 0;
                state.locked = false;
                state.lastOwnerSeq = 0;
            }

            if (seq <= state.lastAppliedSeq)
            {
                return false;
            }

            if (state.locked && !locked)
            {
                return false;
            }

            state.lastAppliedSeq = seq;
            if (seq > state.authoritySeq)
            {
                state.authoritySeq = seq;
            }

            if (locked)
            {
                state.locked = true;
            }

            hardAlign = isFinal || locked;
            return true;
        }

        public void SeedFromSnapshot(string key, int epoch, uint seq, bool locked)
        {
            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch)
            {
                if (epoch < state.epoch)
                {
                    return;
                }

                state.epoch = epoch;
                state.authoritySeq = 0;
                state.lastAppliedSeq = 0;
                state.locked = false;
                state.lastOwnerSeq = 0;
            }

            if (seq >= state.lastAppliedSeq)
            {
                state.lastAppliedSeq = seq;
            }

            if (seq > state.authoritySeq)
            {
                state.authoritySeq = seq;
            }

            state.locked = locked;
        }

        public uint MarkLocked(string key, int epoch)
        {
            ChannelState state = GetOrCreate(key, epoch);
            if (state.epoch != epoch)
            {
                state.epoch = epoch;
                state.authoritySeq = 0;
                state.lastAppliedSeq = 0;
                state.lastOwnerSeq = 0;
            }

            state.locked = true;
            state.ownerClientId = 0;
            state.lastHeld = false;
            state.authoritySeq++;
            if (state.authoritySeq == 0)
            {
                state.authoritySeq = 1;
            }

            return state.authoritySeq;
        }

        public bool IsLocked(string key)
        {
            ChannelState state;
            return channels.TryGetValue(key ?? string.Empty, out state) && state.locked;
        }

        public void ClearLock(string key)
        {
            ChannelState state;
            if (channels.TryGetValue(key ?? string.Empty, out state))
            {
                state.locked = false;
            }
        }

        private ChannelState GetOrCreate(string key, int epoch)
        {
            string normalized = key ?? string.Empty;
            ChannelState state;
            if (!channels.TryGetValue(normalized, out state))
            {
                state = new ChannelState { epoch = epoch };
                channels[normalized] = state;
            }

            return state;
        }
    }

    public enum BpfHostSyncDirectiveKind : byte
    {
        RetryTargeted = 0,
        SendSnapshot = 1,
    }

    public struct BpfHostSyncDirective
    {
        public ulong clientId;
        public BpfHostSyncDirectiveKind kind;
        public int reason;
    }

    public enum BpfHostAckResult : byte
    {
        Ok = 0,
        LaggingVersion = 1,
        HashMismatch = 2,
        EpochMismatch = 3,
        UnknownClient = 4,
    }

    /// <summary>
    /// Host 侧每客户端确认/超时跟踪。
    /// 定向重发按 snapshotRetrySeconds/(retryCount+1) 间隔在超时点前完成；
    /// 到 deadline 仍无匹配 Ack 时触发完整快照。
    /// </summary>
    public sealed class BpfHostSyncTracker
    {
        private sealed class ClientState
        {
            public ulong clientId;
            public int lastKnownVersion;
            public int lastAckVersion = -1;
            public ulong lastAckHash;
            public float lastAckTime;
            public bool hasPending;
            public int pendingVersion;
            public ulong pendingHash;
            public float pendingSince;
            public int retries;
            public bool snapshotInFlight;
            public int snapshotVersion;
            public float snapshotSince;
        }

        private readonly Dictionary<ulong, ClientState> clients =
            new Dictionary<ulong, ClientState>();

        public int Count => clients.Count;

        public bool Contains(ulong clientId)
        {
            return clients.ContainsKey(clientId);
        }

        public void OnConnected(ulong clientId, float now)
        {
            clients[clientId] = new ClientState
            {
                clientId = clientId,
                lastAckTime = now,
                snapshotSince = now,
            };
        }

        public void OnDisconnected(ulong clientId)
        {
            clients.Remove(clientId);
        }

        public void Reset()
        {
            clients.Clear();
        }

        public bool IsSnapshotInFlight(ulong clientId)
        {
            ClientState state;
            return clients.TryGetValue(clientId, out state) && state.snapshotInFlight;
        }

        public int PendingRetryCount(ulong clientId)
        {
            ClientState state;
            return clients.TryGetValue(clientId, out state) ? state.retries : 0;
        }

        public void TrackCommit(ulong clientId, int version, ulong hash, float now)
        {
            ClientState state = Ensure(clientId, now);
            state.lastKnownVersion = version;
            if (state.snapshotInFlight)
            {
                return;
            }

            state.hasPending = true;
            state.pendingVersion = version;
            state.pendingHash = hash;
            state.pendingSince = now;
            state.retries = 0;
        }

        public void TrackSnapshot(ulong clientId, int version, float now)
        {
            ClientState state = Ensure(clientId, now);
            state.lastKnownVersion = version;
            state.snapshotInFlight = true;
            state.snapshotVersion = version;
            state.snapshotSince = now;
            state.hasPending = false;
            state.retries = 0;
        }

        public void ClearSnapshot(ulong clientId)
        {
            ClientState state;
            if (clients.TryGetValue(clientId, out state))
            {
                state.snapshotInFlight = false;
            }
        }

        public BpfHostAckResult OnAck(ulong clientId, int epoch, int version, ulong hash,
            bool snapshotReady, int currentEpoch, int currentVersion, ulong currentHash, float now)
        {
            ClientState state;
            if (!clients.TryGetValue(clientId, out state))
            {
                return BpfHostAckResult.UnknownClient;
            }

            if (epoch != currentEpoch)
            {
                return BpfHostAckResult.EpochMismatch;
            }

            state.lastAckVersion = version;
            state.lastAckHash = hash;
            state.lastAckTime = now;
            if (version > state.lastKnownVersion)
            {
                state.lastKnownVersion = version;
            }

            bool snapshotMatched = snapshotReady && state.snapshotInFlight &&
                version >= state.snapshotVersion && hash == currentHash;
            if (snapshotMatched)
            {
                state.snapshotInFlight = false;
            }

            if (version < currentVersion)
            {
                return BpfHostAckResult.LaggingVersion;
            }

            if (hash != currentHash)
            {
                return BpfHostAckResult.HashMismatch;
            }

            if (state.hasPending)
            {
                if (version < state.pendingVersion || hash != state.pendingHash)
                {
                    return version < state.pendingVersion
                        ? BpfHostAckResult.LaggingVersion
                        : BpfHostAckResult.HashMismatch;
                }

                state.hasPending = false;
                state.retries = 0;
            }

            if (state.snapshotInFlight && snapshotReady && hash == currentHash && version >= currentVersion)
            {
                state.snapshotInFlight = false;
            }

            return BpfHostAckResult.Ok;
        }

        public void Tick(float now, float timeoutSeconds, int retryCount, float ackTimeoutSeconds,
            List<BpfHostSyncDirective> directives)
        {
            if (directives == null)
            {
                return;
            }

            float timeout = Math.Max(0.1f, timeoutSeconds);
            int retries = Math.Max(0, retryCount);
            float retryInterval = timeout / (retries + 1f);
            foreach (KeyValuePair<ulong, ClientState> pair in clients)
            {
                ClientState state = pair.Value;
                if (state.snapshotInFlight)
                {
                    if (now - state.snapshotSince >= timeout)
                    {
                        state.snapshotSince = now;
                        directives.Add(new BpfHostSyncDirective
                        {
                            clientId = state.clientId,
                            kind = BpfHostSyncDirectiveKind.SendSnapshot,
                            reason = BpfSnapshotRequestReason.SnapshotTimeout,
                        });
                    }

                    continue;
                }

                if (state.hasPending)
                {
                    float elapsed = now - state.pendingSince;
                    if (elapsed >= timeout)
                    {
                        state.hasPending = false;
                        state.retries = 0;
                        directives.Add(new BpfHostSyncDirective
                        {
                            clientId = state.clientId,
                            kind = BpfHostSyncDirectiveKind.SendSnapshot,
                            reason = BpfSnapshotRequestReason.SnapshotTimeout,
                        });
                        continue;
                    }

                    while (state.retries < retries && elapsed >= retryInterval * (state.retries + 1))
                    {
                        state.retries++;
                        directives.Add(new BpfHostSyncDirective
                        {
                            clientId = state.clientId,
                            kind = BpfHostSyncDirectiveKind.RetryTargeted,
                            reason = BpfSnapshotRequestReason.Desync,
                        });
                    }

                    continue;
                }

                if (ackTimeoutSeconds > 0f && now - state.lastAckTime >= ackTimeoutSeconds)
                {
                    state.lastAckTime = now;
                    directives.Add(new BpfHostSyncDirective
                    {
                        clientId = state.clientId,
                        kind = BpfHostSyncDirectiveKind.SendSnapshot,
                        reason = BpfSnapshotRequestReason.Desync,
                    });
                }
            }
        }

        private ClientState Ensure(ulong clientId, float now)
        {
            ClientState state;
            if (!clients.TryGetValue(clientId, out state))
            {
                state = new ClientState { clientId = clientId, lastAckTime = now };
                clients[clientId] = state;
            }

            return state;
        }
    }

    /// <summary>
    /// Client 完整快照事务暂存器：按 manifest 跟踪各段分片，
    /// 只有全部段收齐且被确认后才允许提交。
    /// </summary>
    public sealed class BpfClientSnapshotBuffer
    {
        private sealed class SectionParts
        {
            public int partCount;
            public readonly HashSet<int> received = new HashSet<int>();
        }

        private readonly Dictionary<int, SectionParts> sections = new Dictionary<int, SectionParts>();

        public string SnapshotId { get; private set; } = string.Empty;
        public int Epoch { get; private set; }
        public int StateVersion { get; private set; }
        public ulong StateHash { get; private set; }
        public int ExpectedMask { get; private set; }
        public bool IsStaging { get; private set; }

        public bool Begin(string snapshotId, int epoch, int stateVersion, ulong stateHash, int sectionMask)
        {
            if (string.IsNullOrEmpty(snapshotId) || sectionMask == 0)
            {
                return false;
            }

            SnapshotId = snapshotId;
            Epoch = epoch;
            StateVersion = stateVersion;
            StateHash = stateHash;
            ExpectedMask = sectionMask;
            sections.Clear();
            IsStaging = true;
            return true;
        }

        public void Cancel()
        {
            IsStaging = false;
            SnapshotId = string.Empty;
            ExpectedMask = 0;
            sections.Clear();
        }

        public bool Matches(string snapshotId, int epoch, int version)
        {
            return IsStaging && epoch == Epoch && version == StateVersion &&
                string.Equals(snapshotId ?? string.Empty, SnapshotId, StringComparison.Ordinal);
        }

        public bool AcceptSectionPart(int section, int partIndex, int partCount, out bool sectionComplete)
        {
            sectionComplete = false;
            if (!IsStaging || (ExpectedMask & section) == 0 || partCount <= 0 ||
                partIndex < 0 || partIndex >= partCount)
            {
                return false;
            }

            SectionParts parts;
            if (!sections.TryGetValue(section, out parts))
            {
                parts = new SectionParts { partCount = partCount };
                sections[section] = parts;
            }
            else if (parts.partCount != partCount)
            {
                return false;
            }

            parts.received.Add(partIndex);
            sectionComplete = parts.received.Count >= parts.partCount;
            return true;
        }

        public bool IsSectionComplete(int section)
        {
            SectionParts parts;
            return sections.TryGetValue(section, out parts) &&
                parts.partCount > 0 && parts.received.Count >= parts.partCount;
        }

        public int ReceivedMask
        {
            get
            {
                int mask = 0;
                foreach (KeyValuePair<int, SectionParts> pair in sections)
                {
                    if (pair.Value.partCount > 0 && pair.Value.received.Count >= pair.Value.partCount)
                    {
                        mask |= pair.Key;
                    }
                }

                return mask;
            }
        }

        public bool HasAllSections => (ReceivedMask & ExpectedMask) == ExpectedMask;
    }
}
