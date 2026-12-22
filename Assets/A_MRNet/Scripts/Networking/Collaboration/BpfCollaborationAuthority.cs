using System;
using System.Collections.Generic;

namespace Bpf.Networking
{
    /// <summary>
    /// Host 侧纯 C# 协作权威状态机。
    ///
    /// 职责：
    ///   - 维护单一递增的 stateVersion 与共享流程位置（节点/题目/面板快照）；
    ///   - 按真实发送者维护 requestSeq 去重窗口，重复包只返回同一结果不重复执行；
    ///   - 校验阶段、范围、上下文与全局操作 expectedStateVersion；
    ///   - 维护按节点/模块保存的专用状态；
    ///   - 维护同一独占对象的先到先得仲裁。
    ///
    /// 不依赖 UnityEngine，便于 EditMode/纯 C# 测试直接构造 Host/Client 三端模型。
    /// </summary>
    public sealed class BpfCollaborationAuthority
    {
        public const int RetainedRequestWindow = 64;

        private sealed class ClientRequestWindow
        {
            public uint highestSeq;
            public readonly Dictionary<uint, BpfRequestOutcome> retained =
                new Dictionary<uint, BpfRequestOutcome>();
            public readonly List<uint> order = new List<uint>();
        }

        private readonly Dictionary<ulong, ClientRequestWindow> requestWindows =
            new Dictionary<ulong, ClientRequestWindow>();
        private readonly Dictionary<string, BpfModuleStateRecord> moduleStates =
            new Dictionary<string, BpfModuleStateRecord>(StringComparer.Ordinal);

        private BpfTopicSnapshot topic = BpfTopicSnapshot.Empty;

        public int StateVersion { get; private set; }
        public string ActiveNodeName => topic.nodeName ?? string.Empty;
        public string ActiveTopicName => topic.topicName ?? string.Empty;
        public BpfTopicSnapshot TopicSnapshot => topic;
        public BpfObjectClaimTable Claims { get; } = new BpfObjectClaimTable();

        public int ModuleStateCount => moduleStates.Count;
        public int RetainedRequestCount
        {
            get
            {
                int count = 0;
                foreach (KeyValuePair<ulong, ClientRequestWindow> pair in requestWindows)
                {
                    count += pair.Value.retained.Count;
                }

                return count;
            }
        }

        public static string ModuleStateKey(string nodeName, string moduleKey)
        {
            return (nodeName ?? string.Empty) + "|" + (moduleKey ?? string.Empty);
        }

        public static bool RequiresExactStateVersion(BpfOperationKind operation)
        {
            switch (operation)
            {
                case BpfOperationKind.FlowNavigate:
                case BpfOperationKind.ChoiceSelect:
                case BpfOperationKind.ButtonSubmit:
                case BpfOperationKind.TextInput:
                case BpfOperationKind.Draw:
                case BpfOperationKind.QrPaste:
                case BpfOperationKind.ModuleComplete:
                    return true;
                default:
                    // 抓取/释放/放置/独立业务点击并行处理，按 Host 当前对象状态校验。
                    return false;
            }
        }

        /// <summary>会话开始/房间重置：清空版本、去重窗口、模块状态与对象占用。</summary>
        public void ResetSession()
        {
            StateVersion = 0;
            topic = BpfTopicSnapshot.Empty;
            requestWindows.Clear();
            moduleStates.Clear();
            Claims.Clear();
        }

        /// <summary>重连时清理某个客户端旧连接的去重记录与占用。</summary>
        public void OnClientReconnected(ulong clientId)
        {
            requestWindows.Remove(clientId);
            Claims.ReleaseByOwner(clientId);
        }

        public void OnClientDisconnected(ulong clientId)
        {
            requestWindows.Remove(clientId);
            Claims.ReleaseByOwner(clientId);
        }

        /// <summary>Host 捕获/刷新当前面板权威状态。changed 时按需递增 stateVersion。</summary>
        public bool SyncTopicSnapshot(BpfTopicSnapshot snapshot, bool incrementVersion = true)
        {
            Normalize(ref snapshot);
            bool changed = !topic.SameContent(snapshot);
            topic = snapshot;
            if (changed && incrementVersion)
            {
                StateVersion++;
            }

            return changed;
        }

        /// <summary>Host 在初始化/切题后直接设置当前流程位置（空值保持原值）。</summary>
        public void SetActiveContext(string nodeName, string topicName)
        {
            if (!string.IsNullOrEmpty(nodeName))
            {
                topic.nodeName = nodeName;
            }

            if (!string.IsNullOrEmpty(topicName))
            {
                topic.topicName = topicName;
            }
        }

        public void BumpStateVersion()
        {
            StateVersion++;
        }

        /// <summary>Host 写入模块权威状态；相同内容不递增版本。</summary>
        public bool SyncModuleState(string nodeName, string moduleKey, string stateJson,
            bool incrementVersion = true)
        {
            string key = ModuleStateKey(nodeName, moduleKey);
            string normalized = stateJson ?? string.Empty;
            BpfModuleStateRecord existing;
            if (moduleStates.TryGetValue(key, out existing) &&
                string.Equals(existing.stateJson ?? string.Empty, normalized, StringComparison.Ordinal))
            {
                return false;
            }

            if (incrementVersion)
            {
                StateVersion++;
            }

            moduleStates[key] = new BpfModuleStateRecord
            {
                nodeName = nodeName ?? string.Empty,
                moduleKey = moduleKey ?? string.Empty,
                stateJson = normalized,
                stateVersion = StateVersion,
            };
            return true;
        }

        public bool TryGetModuleState(string nodeName, string moduleKey, out BpfModuleStateRecord record)
        {
            return moduleStates.TryGetValue(ModuleStateKey(nodeName, moduleKey), out record);
        }

        public List<BpfModuleStateRecord> SnapshotModuleStates()
        {
            List<BpfModuleStateRecord> result = new List<BpfModuleStateRecord>(moduleStates.Values);
            result.Sort((a, b) => string.CompareOrdinal(
                ModuleStateKey(a.nodeName, a.moduleKey),
                ModuleStateKey(b.nodeName, b.moduleKey)));
            return result;
        }

        public void ClearModuleStatesForNode(string nodeName)
        {
            List<string> keys = null;
            foreach (KeyValuePair<string, BpfModuleStateRecord> pair in moduleStates)
            {
                if (string.Equals(pair.Value.nodeName, nodeName, StringComparison.Ordinal))
                {
                    if (keys == null) keys = new List<string>();
                    keys.Add(pair.Key);
                }
            }

            if (keys == null)
            {
                return;
            }

            for (int i = 0; i < keys.Count; i++)
            {
                moduleStates.Remove(keys[i]);
            }
        }

        /// <summary>
        /// 裁决并执行一条请求。
        ///
        /// 校验顺序固定：
        ///   1. 阶段必须为 Playing；
        ///   2. 权限只取真实发送者 SenderClientId（忽略载荷自报 clientId）；
        ///   3. 范围与当前权威上下文一致；
        ///   4. 同一 requestSeq 去重 / 落后包判过期；
        ///   5. 全局操作要求 expectedStateVersion 精确匹配；
        ///   6. 执行原业务逻辑并按需递增 stateVersion。
        /// </summary>
        public BpfRequestOutcome EvaluateAndExecute(in BpfRequestEnvelope request, bool isPlaying,
            Func<BpfRequestEnvelope, BpfAuthorityExecutionResult> execute)
        {
            if (!isPlaying)
            {
                return new BpfRequestOutcome
                {
                    Accepted = false,
                    StateVersion = StateVersion,
                    Reason = "not_playing",
                };
            }

            if (request.SenderClientId == ulong.MaxValue)
            {
                return new BpfRequestOutcome
                {
                    Accepted = false,
                    StateVersion = StateVersion,
                    Reason = "invalid_sender",
                };
            }

            // requestSeq == 0 兼容旧自测/旧调用构造的载荷：不参与去重，但其余校验照常。
            bool trackSequence = request.RequestSeq > 0;
            ClientRequestWindow window = null;
            if (trackSequence)
            {
                if (!requestWindows.TryGetValue(request.SenderClientId, out window))
                {
                    window = new ClientRequestWindow();
                    requestWindows[request.SenderClientId] = window;
                }

                BpfRequestOutcome retained;
                if (window.retained.TryGetValue(request.RequestSeq, out retained))
                {
                    retained.IsDuplicate = true;
                    retained.StateChanged = false;
                    return retained;
                }

                if (request.RequestSeq < window.highestSeq)
                {
                    BpfRequestOutcome stale = new BpfRequestOutcome
                    {
                        Accepted = false,
                        IsStale = true,
                        StateVersion = StateVersion,
                        Reason = "stale_request_seq",
                    };
                    return stale;
                }

                window.highestSeq = request.RequestSeq;
            }

            string rejectReason = ValidateContext(request, out bool contextBootstrapped);
            if (rejectReason != null)
            {
                BpfRequestOutcome rejected = RecordOutcome(window, request.RequestSeq, new BpfRequestOutcome
                {
                    Accepted = false,
                    StateVersion = StateVersion,
                    Reason = rejectReason,
                }, trackSequence);
                return rejected;
            }

            if (RequiresExactStateVersion(request.Operation) &&
                request.ExpectedStateVersion != StateVersion)
            {
                BpfRequestOutcome mismatch = RecordOutcome(window, request.RequestSeq, new BpfRequestOutcome
                {
                    Accepted = false,
                    StateVersion = StateVersion,
                    Reason = "state_version_mismatch(" + request.ExpectedStateVersion
                        + "!=" + StateVersion + ")",
                }, trackSequence);
                return mismatch;
            }

            if (!contextBootstrapped && topic.nodeName.Length == 0 &&
                !string.IsNullOrEmpty(request.NodeName) &&
                BpfCollaborationScope.IsSupportedNode(request.NodeName))
            {
                topic.nodeName = request.NodeName;
                topic.topicName = request.TopicName ?? string.Empty;
            }

            BpfAuthorityExecutionResult execution;
            try
            {
                execution = execute != null
                    ? execute(request)
                    : BpfAuthorityExecutionResult.Reject("no_executor");
            }
            catch (Exception e)
            {
                execution = BpfAuthorityExecutionResult.Reject("exception:" + e.Message);
            }

            if (execution.Accepted && execution.StateChanged)
            {
                StateVersion++;
            }

            BpfRequestOutcome outcome = new BpfRequestOutcome
            {
                Accepted = execution.Accepted,
                StateChanged = execution.Accepted && execution.StateChanged,
                StateVersion = StateVersion,
                Reason = execution.Reason ?? string.Empty,
                AuthoritativeState = execution.AuthoritativeState ?? string.Empty,
            };

            return RecordOutcome(window, request.RequestSeq, outcome, trackSequence);
        }

        private string ValidateContext(in BpfRequestEnvelope request, out bool bootstrapped)
        {
            bootstrapped = false;
            string node = request.NodeName ?? string.Empty;
            string topicName = request.TopicName ?? string.Empty;

            if (!string.IsNullOrEmpty(node) && !BpfCollaborationScope.IsSupportedNode(node))
            {
                if (BpfCollaborationScope.IsLegacyOnlyNode(node))
                {
                    return "legacy_node_out_of_scope";
                }

                if (BpfCollaborationScope.IsExcludedNode(node))
                {
                    return "excluded_node_out_of_scope";
                }

                return "unsupported_node";
            }

            if (request.Operation == BpfOperationKind.FlowNavigate)
            {
                // 流程导航的“源上下文”必须与 Host 当前节点一致；目标节点由流程动作语义决定。
                if (!string.IsNullOrEmpty(node) && !string.IsNullOrEmpty(topic.nodeName) &&
                    !string.Equals(node, topic.nodeName, StringComparison.Ordinal))
                {
                    return "flow_context_mismatch";
                }

                return null;
            }

            if (string.IsNullOrEmpty(node))
            {
                return "missing_node_context";
            }

            if (!BpfCollaborationScope.IsSupportedNode(node))
            {
                return "unsupported_node";
            }

            if (string.IsNullOrEmpty(topic.nodeName))
            {
                // 首次收到该节点操作时，由 Host 已捕获的空上下文作为起点。
                bootstrapped = true;
                return null;
            }

            if (!string.Equals(node, topic.nodeName, StringComparison.Ordinal))
            {
                return "stale_node_context";
            }

            if (!string.IsNullOrEmpty(topicName) && !string.IsNullOrEmpty(topic.topicName) &&
                !string.Equals(topicName, topic.topicName, StringComparison.Ordinal))
            {
                return "stale_topic_context";
            }

            // M06/M07 的机架生成/放置载荷中的 stepIndex 表示装配子步骤索引，
            // 不同于题目面板步号，不参与面板步骤新鲜度校验。
            string requestAction = request.ActionKey ?? string.Empty;
            bool rackAssemblyAction = requestAction.IndexOf("|RackSpawn|", StringComparison.Ordinal) >= 0
                || requestAction.IndexOf("|RackPlacement", StringComparison.Ordinal) >= 0;
            bool stepIndexIsSubStep = rackAssemblyAction &&
                (request.Operation == BpfOperationKind.ModuleAction ||
                 request.Operation == BpfOperationKind.Placement);
            if (!stepIndexIsSubStep && request.StepIndex != topic.stepIndex)
            {
                return "stale_step_context";
            }

            return null;
        }

        private BpfRequestOutcome RecordOutcome(ClientRequestWindow window, uint seq,
            BpfRequestOutcome outcome, bool trackSequence)
        {
            if (!trackSequence || window == null)
            {
                return outcome;
            }

            window.retained[seq] = outcome;
            window.order.Add(seq);
            while (window.order.Count > RetainedRequestWindow)
            {
                uint oldest = window.order[0];
                window.order.RemoveAt(0);
                window.retained.Remove(oldest);
            }

            return outcome;
        }

        private static void Normalize(ref BpfTopicSnapshot snapshot)
        {
            snapshot.nodeName = snapshot.nodeName ?? string.Empty;
            snapshot.topicName = snapshot.topicName ?? string.Empty;
            snapshot.selection = snapshot.selection ?? string.Empty;
            snapshot.formValues = snapshot.formValues ?? string.Empty;
            snapshot.specialState = snapshot.specialState ?? string.Empty;
        }
    }
}
