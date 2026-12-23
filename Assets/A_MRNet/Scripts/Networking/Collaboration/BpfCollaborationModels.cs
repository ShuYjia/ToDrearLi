using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Collections;

namespace Bpf.Networking
{
    /// <summary>协议 v5 支持的全员协作操作类型。</summary>
    public enum BpfOperationKind : byte
    {
        BusinessClick = 0,
        FlowNavigate = 1,
        ChoiceSelect = 2,
        ButtonSubmit = 3,
        TextInput = 4,
        Draw = 5,
        QrPaste = 6,
        Grab = 7,
        Release = 8,
        Placement = 9,
        ModuleComplete = 10,
        ModuleAction = 11,
    }

    /// <summary>流程导航动作。</summary>
    public enum BpfFlowAction : byte
    {
        SelectModule = 0,
        SelectTopic = 1,
        NextTopic = 2,
        Skip = 3,
        Exit = 4,
        Confirm = 5,
    }

    /// <summary>
    /// 协作范围：只有 M02 与 M05–M11 启用房间级共享流程。
    /// 01 保留现有联机能力不扩展；03/04 不纳入本次改动。
    /// </summary>
    public static class BpfCollaborationScope
    {
        public const string M02 = "02服务器系统安装";
        public const string M05 = "05划线贴码";
        public const string M06 = "06货架安装";
        public const string M07 = "07播种墙安装";
        public const string M08 = "08充电桩安装";
        public const string M09 = "09机器人入场";
        public const string M10 = "10货架入场";
        public const string M11 = "11流程测试";

        public const string LegacyM01 = "01服务器网络搭建";
        public const string ExcludedM03 = "03RMS软件系统安装";
        public const string ExcludedM04 = "04RMS系统导入地图";

        private static readonly string[] SupportedNodes =
        {
            M02, M05, M06, M07, M08, M09, M10, M11,
        };

        public static IReadOnlyList<string> AllSupportedNodes => SupportedNodes;

        public static bool IsSupportedNode(string nodeName)
        {
            if (string.IsNullOrEmpty(nodeName))
            {
                return false;
            }

            for (int i = 0; i < SupportedNodes.Length; i++)
            {
                if (string.Equals(SupportedNodes[i], nodeName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>01 节点保留旧联机路径但不在本次全员协作范围内。</summary>
        public static bool IsLegacyOnlyNode(string nodeName)
        {
            return string.Equals(LegacyM01, nodeName, StringComparison.Ordinal);
        }

        public static bool IsExcludedNode(string nodeName)
        {
            return string.Equals(ExcludedM03, nodeName, StringComparison.Ordinal)
                || string.Equals(ExcludedM04, nodeName, StringComparison.Ordinal);
        }
    }

    /// <summary>统一请求信封。权限判断只使用真实 NGO 发送者，不使用 ReportedClientId。</summary>
    public struct BpfRequestEnvelope
    {
        public ulong SenderClientId;
        public ulong ReportedClientId;
        public uint RequestSeq;
        public int ExpectedStateVersion;
        public BpfOperationKind Operation;
        public string ActionKey;
        public string NodeName;
        public string TopicName;
        public int StepIndex;
        public BpfObjectId ObjectId;
        public string TargetPath;
        public string InputData;
        public string SpecialState;

        public static BpfRequestEnvelope FromPayload(ulong senderClientId, BpfInteractionRequestPayload payload)
        {
            return new BpfRequestEnvelope
            {
                SenderClientId = senderClientId,
                ReportedClientId = payload.clientId,
                RequestSeq = payload.requestSeq,
                ExpectedStateVersion = payload.expectedStateVersion,
                Operation = (BpfOperationKind)payload.operation,
                ActionKey = payload.actionKey.ToString(),
                NodeName = payload.nodeName.ToString(),
                TopicName = payload.topicName.ToString(),
                StepIndex = payload.stepIndex,
                ObjectId = payload.id,
                TargetPath = payload.targetPath.ToString(),
                InputData = payload.inputData.ToString(),
                SpecialState = payload.specialState.ToString(),
            };
        }
    }

    /// <summary>题目面板的权威快照。</summary>
    public struct BpfTopicSnapshot
    {
        public string nodeName;
        public string topicName;
        public int stepIndex;
        public int haveScore;
        public int errorNum;
        public bool isSubmit;
        public string selection;
        public string formValues;
        public string specialState;

        public static BpfTopicSnapshot Empty => new BpfTopicSnapshot
        {
            nodeName = string.Empty,
            topicName = string.Empty,
            selection = string.Empty,
            formValues = string.Empty,
            specialState = string.Empty,
        };

        public bool HasContext => !string.IsNullOrEmpty(nodeName) || !string.IsNullOrEmpty(topicName);

        public bool SameContent(in BpfTopicSnapshot other)
        {
            return string.Equals(nodeName ?? string.Empty, other.nodeName ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(topicName ?? string.Empty, other.topicName ?? string.Empty, StringComparison.Ordinal)
                && stepIndex == other.stepIndex
                && haveScore == other.haveScore
                && errorNum == other.errorNum
                && isSubmit == other.isSubmit
                && string.Equals(selection ?? string.Empty, other.selection ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(formValues ?? string.Empty, other.formValues ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(specialState ?? string.Empty, other.specialState ?? string.Empty, StringComparison.Ordinal);
        }

        public static BpfTopicSnapshot FromPayload(in BpfTopicStatePayload payload)
        {
            return new BpfTopicSnapshot
            {
                nodeName = payload.nodeName.ToString(),
                topicName = payload.topicName.ToString(),
                stepIndex = payload.stepIndex,
                haveScore = payload.haveScore,
                errorNum = payload.errorNum,
                isSubmit = payload.isSubmit,
                selection = payload.selection.ToString(),
                formValues = payload.formValues.ToString(),
                specialState = payload.specialState.ToString(),
            };
        }
    }

    /// <summary>Host 权威接受请求后由业务逻辑返回的执行结果。</summary>
    public struct BpfAuthorityExecutionResult
    {
        public bool Accepted;
        public bool StateChanged;
        public string Reason;
        public string AuthoritativeState;
        public string BroadcastModuleKey;
        public string BroadcastModuleState;

        public static BpfAuthorityExecutionResult Ok(bool stateChanged = true, string authoritativeState = null)
        {
            return new BpfAuthorityExecutionResult
            {
                Accepted = true,
                StateChanged = stateChanged,
                Reason = string.Empty,
                AuthoritativeState = authoritativeState ?? string.Empty,
            };
        }

        public static BpfAuthorityExecutionResult Reject(string reason)
        {
            return new BpfAuthorityExecutionResult
            {
                Accepted = false,
                StateChanged = false,
                Reason = reason ?? "rejected",
                AuthoritativeState = string.Empty,
            };
        }
    }

    /// <summary>请求裁决结果。</summary>
    public struct BpfRequestOutcome
    {
        public bool Accepted;
        public bool IsDuplicate;
        public bool IsStale;
        public bool StateChanged;
        public int StateVersion;
        public string Reason;
        public string AuthoritativeState;

        public override string ToString()
        {
            return (Accepted ? "ACCEPT" : "REJECT")
                + (IsDuplicate ? "(dup)" : string.Empty)
                + (IsStale ? "(stale)" : string.Empty)
                + " v" + StateVersion
                + (string.IsNullOrEmpty(Reason) ? string.Empty : " " + Reason);
        }
    }

    /// <summary>模块专用权威状态记录。</summary>
    public struct BpfModuleStateRecord
    {
        public string nodeName;
        public string moduleKey;
        public string stateJson;
        public int stateVersion;
    }

    /// <summary>
    /// 精简的扁平 JSON 对象工具。协作载荷的输入值/模块状态统一使用
    /// `{"key":"value",...}` 形式；只序列化字符串值，解析时兼容数字/布尔并转成字符串。
    /// 这样既保持 JSON 可读，又避免引入额外 JSON 依赖与嵌套结构的不确定性。
    /// </summary>
    public static class BpfCollabJson
    {
        public static string Serialize(IDictionary<string, string> values)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('{');
            if (values != null && values.Count > 0)
            {
                List<string> keys = new List<string>(values.Keys);
                keys.Sort(StringComparer.Ordinal);
                bool first = true;
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    if (key == null)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        sb.Append(',');
                    }

                    first = false;
                    AppendEscaped(sb, key);
                    sb.Append(':');
                    AppendEscaped(sb, values[key] ?? string.Empty);
                }
            }

            sb.Append('}');
            return sb.ToString();
        }

        public static string FromPairs(params string[] pairs)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pairs != null)
            {
                for (int i = 0; i + 1 < pairs.Length; i += 2)
                {
                    if (pairs[i] != null)
                    {
                        map[pairs[i]] = pairs[i + 1] ?? string.Empty;
                    }
                }
            }

            return Serialize(map);
        }

        /// <summary>统一模块状态字符串：null/空白/"{}" 规范为 "{}"，避免两端哈希不一致。</summary>
        public static string NormalizeState(string stateJson)
        {
            string text = stateJson ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                return "{}";
            }

            return string.Equals(text.Trim(), "{}", StringComparison.Ordinal) ? "{}" : text;
        }

        public static Dictionary<string, string> Parse(string json)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(json))
            {
                return map;
            }

            int index = 0;
            SkipWhitespace(json, ref index);
            if (index >= json.Length || json[index] != '{')
            {
                return map;
            }

            index++;
            while (index < json.Length)
            {
                SkipWhitespace(json, ref index);
                if (index >= json.Length)
                {
                    break;
                }

                if (json[index] == '}')
                {
                    break;
                }

                if (json[index] == ',')
                {
                    index++;
                    continue;
                }

                if (json[index] != '"')
                {
                    break;
                }

                string key;
                if (!ReadString(json, ref index, out key))
                {
                    break;
                }

                SkipWhitespace(json, ref index);
                if (index >= json.Length || json[index] != ':')
                {
                    break;
                }

                index++;
                SkipWhitespace(json, ref index);
                string value = ReadScalar(json, ref index);
                map[key] = value;
            }

            return map;
        }

        public static string Get(string json, string key, string fallback = "")
        {
            return Get(Parse(json), key, fallback);
        }

        public static string Get(IDictionary<string, string> map, string key, string fallback = "")
        {
            string value;
            if (map != null && map.TryGetValue(key ?? string.Empty, out value))
            {
                return value;
            }

            return fallback;
        }

        public static int GetInt(string json, string key, int fallback = 0)
        {
            return GetInt(Parse(json), key, fallback);
        }

        public static int GetInt(IDictionary<string, string> map, string key, int fallback = 0)
        {
            int value;
            return int.TryParse(Get(map, key, string.Empty), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        public static bool GetBool(string json, string key, bool fallback = false)
        {
            return GetBool(Parse(json), key, fallback);
        }

        public static bool GetBool(IDictionary<string, string> map, string key, bool fallback = false)
        {
            string raw = Get(map, key, string.Empty);
            bool value;
            if (bool.TryParse(raw, out value))
            {
                return value;
            }

            return raw == "1" || fallback;
        }

        private static void AppendEscaped(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (value != null)
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < ' ')
                            {
                                sb.Append("\\u");
                                sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                sb.Append(c);
                            }

                            break;
                    }
                }
            }

            sb.Append('"');
        }

        private static void SkipWhitespace(string text, ref int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }
        }

        private static bool ReadString(string text, ref int index, out string value)
        {
            value = string.Empty;
            if (index >= text.Length || text[index] != '"')
            {
                return false;
            }

            index++;
            StringBuilder sb = new StringBuilder();
            while (index < text.Length)
            {
                char c = text[index++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }

                if (c == '\\' && index < text.Length)
                {
                    char esc = text[index++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (index + 4 <= text.Length &&
                                ushort.TryParse(text.Substring(index, 4),
                                    NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code))
                            {
                                sb.Append((char)code);
                                index += 4;
                            }

                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }

                    continue;
                }

                sb.Append(c);
            }

            value = sb.ToString();
            return false;
        }

        private static string ReadScalar(string text, ref int index)
        {
            if (index >= text.Length)
            {
                return string.Empty;
            }

            if (text[index] == '"')
            {
                string value;
                ReadString(text, ref index, out value);
                return value;
            }

            int start = index;
            while (index < text.Length && text[index] != ',' && text[index] != '}')
            {
                index++;
            }

            return text.Substring(start, index - start).Trim();
        }
    }

    /// <summary>
    /// 同一抓取/独占对象的竞争仲裁表。不同对象各自独立，互不阻塞；
    /// 同一对象仅首个获批者持有，释放后其他成员可继续申请。
    /// </summary>
    public sealed class BpfObjectClaimTable
    {
        private readonly Dictionary<string, ulong> owners = new Dictionary<string, ulong>(StringComparer.Ordinal);

        public int Count => owners.Count;

        public bool TryAcquire(string objectKey, ulong clientId, out ulong existingOwner)
        {
            if (string.IsNullOrEmpty(objectKey))
            {
                existingOwner = 0;
                return false;
            }

            if (owners.TryGetValue(objectKey, out existingOwner))
            {
                if (existingOwner == clientId)
                {
                    return true;
                }

                return false;
            }

            owners[objectKey] = clientId;
            existingOwner = clientId;
            return true;
        }

        public bool Release(string objectKey, ulong clientId)
        {
            if (string.IsNullOrEmpty(objectKey))
            {
                return false;
            }

            ulong owner;
            if (!owners.TryGetValue(objectKey, out owner))
            {
                return true;
            }

            if (owner != clientId)
            {
                return false;
            }

            owners.Remove(objectKey);
            return true;
        }

        public bool IsHeldByOther(string objectKey, ulong clientId)
        {
            ulong owner;
            return owners.TryGetValue(objectKey ?? string.Empty, out owner) && owner != clientId;
        }

        public bool TryGetOwner(string objectKey, out ulong owner)
        {
            return owners.TryGetValue(objectKey ?? string.Empty, out owner);
        }

        public void SetOwner(string objectKey, ulong ownerClientId)
        {
            if (string.IsNullOrEmpty(objectKey))
            {
                return;
            }

            if (ownerClientId == 0)
            {
                owners.Remove(objectKey);
            }
            else
            {
                owners[objectKey] = ownerClientId;
            }
        }

        public bool ReleaseByOwner(ulong clientId)
        {
            List<string> keys = null;
            foreach (KeyValuePair<string, ulong> pair in owners)
            {
                if (pair.Value == clientId)
                {
                    if (keys == null) keys = new List<string>();
                    keys.Add(pair.Key);
                }
            }

            if (keys == null)
            {
                return false;
            }

            for (int i = 0; i < keys.Count; i++)
            {
                owners.Remove(keys[i]);
            }

            return true;
        }

        public void Clear()
        {
            owners.Clear();
        }

        public IEnumerable<KeyValuePair<string, ulong>> All => owners;
    }

    /// <summary>快照分片组装器：只收齐同一 snapshotId 的全部分片后才返回完整状态。</summary>
    public sealed class BpfSnapshotAssembler
    {
        private sealed class PendingSnapshot
        {
            public int expectedCount;
            public readonly Dictionary<int, string> parts = new Dictionary<int, string>();
        }

        private readonly Dictionary<string, PendingSnapshot> pending =
            new Dictionary<string, PendingSnapshot>(StringComparer.Ordinal);

        public void Reset()
        {
            pending.Clear();
        }

        /// <summary>
        /// 收一片分片。返回 true 表示同一 snapshotId 的全部 count 片已集齐，
        /// complete 为按 index 拼接后的完整状态（仅含状态字符串）。
        /// 缺片、乱序、重复片都不会提前返回 true。
        /// </summary>
        public bool Collect(BpfCollaborationStatePayload part, out string snapshotId,
            out string moduleKey, out string stateJson)
        {
            snapshotId = part.snapshotId.ToString();
            moduleKey = part.moduleKey.ToString();
            stateJson = string.Empty;

            if (string.IsNullOrEmpty(snapshotId) || part.snapshotCount <= 0 ||
                part.snapshotIndex < 0 || part.snapshotIndex >= part.snapshotCount)
            {
                return false;
            }

            PendingSnapshot state;
            if (!pending.TryGetValue(snapshotId, out state))
            {
                state = new PendingSnapshot { expectedCount = part.snapshotCount };
                pending[snapshotId] = state;
            }
            else if (state.expectedCount != part.snapshotCount)
            {
                // 同一 snapshotId 的分片计数冲突：丢弃该组重新收集。
                pending.Remove(snapshotId);
                return false;
            }

            if (!state.parts.ContainsKey(part.snapshotIndex))
            {
                state.parts[part.snapshotIndex] = part.stateJson.ToString();
            }

            if (state.parts.Count < state.expectedCount)
            {
                return false;
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < state.expectedCount; i++)
            {
                string chunk;
                if (!state.parts.TryGetValue(i, out chunk))
                {
                    return false;
                }

                sb.Append(chunk);
            }

            pending.Remove(snapshotId);
            stateJson = sb.ToString();
            return true;
        }
    }

    /// <summary>把长状态按 UTF-8 字节预算切片，保证单片不超过协作载荷 4KB 限制且不截断字符。</summary>
    public static class BpfSnapshotChunker
    {
        public const int DefaultMaxChars = 3000;

        public static List<string> Split(string stateJson, int maxChars = DefaultMaxChars)
        {
            List<string> chunks = new List<string>();
            if (string.IsNullOrEmpty(stateJson))
            {
                chunks.Add(string.Empty);
                return chunks;
            }

            int byteBudget = Math.Max(64, maxChars);
            int offset = 0;
            while (offset < stateJson.Length)
            {
                int end = offset;
                int bytes = 0;
                while (end < stateJson.Length)
                {
                    int charCount = 1;
                    if (char.IsHighSurrogate(stateJson[end]) && end + 1 < stateJson.Length &&
                        char.IsLowSurrogate(stateJson[end + 1]))
                    {
                        charCount = 2;
                    }

                    int charBytes = Encoding.UTF8.GetByteCount(stateJson, end, charCount);
                    if (end > offset && bytes + charBytes > byteBudget)
                    {
                        break;
                    }

                    bytes += charBytes;
                    end += charCount;
                }

                if (end <= offset)
                {
                    end = offset + 1;
                }

                chunks.Add(stateJson.Substring(offset, end - offset));
                offset = end;
            }

            return chunks;
        }
    }

    /// <summary>FixedString 安全截断工具（按 UTF-8 字节数截断，避免构造时超长）。</summary>
    public static class BpfCollabText
    {
        public static string Clamp(string value, int maxBytes)
        {
            if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            {
                return string.Empty;
            }

            if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            {
                return value;
            }

            int bytes = 0;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < value.Length; i++)
            {
                int charBytes = Encoding.UTF8.GetByteCount(value.Substring(i, 1));
                if (bytes + charBytes > maxBytes)
                {
                    break;
                }

                sb.Append(value[i]);
                bytes += charBytes;
            }

            return sb.ToString();
        }

        public static FixedString64Bytes To64(string value)
        {
            return new FixedString64Bytes(Clamp(value, 60));
        }

        public static FixedString128Bytes To128(string value)
        {
            return new FixedString128Bytes(Clamp(value, 120));
        }

        public static FixedString512Bytes To512(string value)
        {
            return new FixedString512Bytes(Clamp(value, 480));
        }

        public static FixedString4096Bytes To2048(string value)
        {
            // Unity.Collections 没有 2048 容量版本；按 2048 字节语义截断后存入 4096 容器。
            return new FixedString4096Bytes(Clamp(value, 2048));
        }

        public static FixedString4096Bytes To4096(string value)
        {
            return new FixedString4096Bytes(Clamp(value, 4096));
        }
    }

    /// <summary>
    /// 所有模块协作适配器的统一接口。
    /// 通过运行时注册表（见 BpfCollaborationModuleRegistry）发现，无需修改场景 YAML。
    /// </summary>
    public interface IBpfCollaborativeModule
    {
        string ModuleKey { get; }
        string NodeName { get; }

        /// <summary>Host 调用：复用原脚本判定/状态机入口执行请求。</summary>
        bool TryHandleAuthorityRequest(in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult execution);

        /// <summary>Host 调用：捕获本模块当前权威状态 JSON。</summary>
        string CaptureState();

        /// <summary>Client（及应用 Server 副本）调用：应用 Host 权威状态；失败返回 false 供快照事务重试。</summary>
        bool ApplyRemoteState(string stateJson, int stateVersion);

        /// <summary>离开房间/重连时恢复为可重新进入的单机状态。</summary>
        void OnRoomReset();
    }
}
