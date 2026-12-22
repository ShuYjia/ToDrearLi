using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Bpf.Networking.Tests
{
    /// <summary>
    /// PlayMode 覆盖：检查运行时协作组件自动安装，并通过反射驱动真实
    /// Assembly-CSharp 中的 BpfCollaborationAuthority 完成三端版本收敛、
    /// 去重/过期拒绝、对象仲裁与快照分片重组（测试程序集不直接引用业务程序集）。
    /// </summary>
    [TestFixture]
    public sealed class BpfCollaborationPlayModeTests
    {
        private static readonly string[] ExpectedModuleComponents =
        {
            "BpfM02CollaborationSync",
            "BpfM05CollaborationSync",
            "BpfRackAssemblyCollaborationSync",
            "BpfM08CollaborationSync",
            "BpfM09CollaborationSync",
            "BpfM10CollaborationSync",
            "BpfM11CollaborationSync",
        };

        [UnityTest]
        public IEnumerator ModuleAdapters_AreInstalledAutomaticallyWithoutSceneEdits()
        {
            // 等一帧让 AfterSceneLoad 安装器执行。
            yield return null;

            GameObject host = GameObject.Find("BpfCollaborationModules");
            Assert.That(host, Is.Not.Null, "进入 PlayMode 后应自动创建协作模块宿主");
            MonoBehaviour[] components = host.GetComponents<MonoBehaviour>();
            var names = new List<string>();
            int rackSyncCount = 0;
            foreach (MonoBehaviour component in components)
            {
                if (component == null) continue;
                string typeName = component.GetType().Name;
                names.Add(typeName);
                if (typeName == "BpfRackAssemblyCollaborationSync") rackSyncCount++;
            }

            foreach (string expected in ExpectedModuleComponents)
            {
                Assert.That(names, Does.Contain(expected), "缺少协作模块适配器: " + expected);
            }

            Assert.That(rackSyncCount, Is.EqualTo(2), "M06/M07 应各有一个机架装配适配器实例");

            Type runtimeType = FindType("Bpf.Networking.BpfCollaborationRuntime");
            Assert.That(runtimeType, Is.Not.Null);
        }

        [UnityTest]
        public IEnumerator Authority_HostClientAAndB_ConvergeWithVersionAndSequenceRules()
        {
            Type authorityType = FindType("Bpf.Networking.BpfCollaborationAuthority");
            Type topicType = FindType("Bpf.Networking.BpfTopicSnapshot");
            Type envelopeType = FindType("Bpf.Networking.BpfRequestEnvelope");
            Type outcomeType = FindType("Bpf.Networking.BpfRequestOutcome");
            Type resultType = FindType("Bpf.Networking.BpfAuthorityExecutionResult");
            Type operationType = FindType("Bpf.Networking.BpfOperationKind");
            Assert.That(authorityType, Is.Not.Null);
            Assert.That(topicType, Is.Not.Null);
            Assert.That(envelopeType, Is.Not.Null);

            object authority = Activator.CreateInstance(authorityType);
            authorityType.GetMethod("ResetSession").Invoke(authority, null);

            object topic = Activator.CreateInstance(topicType);
            SetField(topicType, topic, "nodeName", "02服务器系统安装");
            SetField(topicType, topic, "topicName", "ip");
            SetField(topicType, topic, "stepIndex", 0);
            SetField(topicType, topic, "selection", string.Empty);
            SetField(topicType, topic, "formValues", "{}");
            SetField(topicType, topic, "specialState", "{}");
            authorityType.GetMethod("SyncTopicSnapshot").Invoke(authority, new[] { topic, (object)false });
            authorityType.GetMethod("SyncModuleState").Invoke(authority,
                new object[] { "02服务器系统安装", "M02", "{\"ipPage\":\"0\"}", false });

            int executionCount = 0;
            Delegate callback = BuildAcceptAllExecutor(envelopeType, resultType, () => executionCount++);
            MethodInfo evaluate = authorityType.GetMethod("EvaluateAndExecute");
            Assert.That(evaluate, Is.Not.Null);

            object flowEnvelope = CreateEnvelope(envelopeType, operationType, 1UL, 1u, 0,
                "FlowNavigate", "SelectModule", "02服务器系统安装", "ip", 0,
                "{\"flow\":\"SelectModule\",\"targetNode\":\"05划线贴码\",\"targetTopic\":\"划线\"}");
            object first = evaluate.Invoke(authority, new[] { flowEnvelope, (object)true, callback });
            Assert.That(GetField(outcomeType, first, "Accepted"), Is.True, first.ToString());
            Assert.That(GetField(outcomeType, first, "StateVersion"), Is.EqualTo(1));
            Assert.That(executionCount, Is.EqualTo(1));

            yield return null;

            // Client B 未应用 v1：全局流程请求被版本校验拒绝，不执行回调。
            object stale = CreateEnvelope(envelopeType, operationType, 2UL, 2u, 0,
                "FlowNavigate", "SelectTopic", "02服务器系统安装", "ip", 0, "{}");
            object staleOutcome = evaluate.Invoke(authority, new[] { stale, (object)true, callback });
            Assert.That(GetField(outcomeType, staleOutcome, "Accepted"), Is.False);
            Assert.That((string)GetField(outcomeType, staleOutcome, "Reason"),
                Does.StartWith("state_version_mismatch"));
            Assert.That(executionCount, Is.EqualTo(1));

            // Client B 应用 v1 后以新序号重试成功，权威版本推进到 2。
            object retryEnvelope = CreateEnvelope(envelopeType, operationType, 2UL, 3u, 1,
                "FlowNavigate", "SelectTopic", "02服务器系统安装", "ip", 0, "{}");
            object retryOutcome = evaluate.Invoke(authority, new[] { retryEnvelope, (object)true, callback });
            Assert.That(GetField(outcomeType, retryOutcome, "Accepted"), Is.True, retryOutcome.ToString());
            Assert.That(GetField(outcomeType, retryOutcome, "StateVersion"), Is.EqualTo(2));
            Assert.That(executionCount, Is.EqualTo(2));

            // 同一发送者重复 requestSeq：返回原结果，不重复执行、不推进版本。
            object duplicateEnvelope = CreateEnvelope(envelopeType, operationType, 2UL, 3u, 1,
                "FlowNavigate", "SelectTopic", "02服务器系统安装", "ip", 0, "{}");
            object duplicateOutcome = evaluate.Invoke(authority, new[] { duplicateEnvelope, (object)true, callback });
            Assert.That(GetField(outcomeType, duplicateOutcome, "IsDuplicate"), Is.True);
            Assert.That(GetField(outcomeType, duplicateOutcome, "Accepted"), Is.True);
            Assert.That(GetField(outcomeType, duplicateOutcome, "StateVersion"), Is.EqualTo(2));
            Assert.That(executionCount, Is.EqualTo(2));

            // 落后于已处理序号窗口：判过期。
            object staleSeqEnvelope = CreateEnvelope(envelopeType, operationType, 2UL, 1u, 0,
                "FlowNavigate", "SelectModule", "02服务器系统安装", "ip", 0, "{}");
            object staleSeqOutcome = evaluate.Invoke(authority, new[] { staleSeqEnvelope, (object)true, callback });
            Assert.That(GetField(outcomeType, staleSeqOutcome, "Accepted"), Is.False);
            Assert.That(GetField(outcomeType, staleSeqOutcome, "IsStale"), Is.True);

            // Host 自己发起操作（本地执行语义）：版本 3，Client A/B 随后快照收敛到 3。
            object hostEnvelope = CreateEnvelope(envelopeType, operationType, 0UL, 1u, 2,
                "ChoiceSelect", "A", "02服务器系统安装", "ip", 0, "{}");
            object hostOutcome = evaluate.Invoke(authority, new[] { hostEnvelope, (object)true, callback });
            Assert.That(GetField(outcomeType, hostOutcome, "Accepted"), Is.True, hostOutcome.ToString());
            Assert.That(GetField(outcomeType, hostOutcome, "StateVersion"), Is.EqualTo(3));

            yield return null;

            object syncResult = authorityType.GetMethod("SnapshotModuleStates").Invoke(authority, null);
            Assert.That(syncResult, Is.Not.Null);
            Assert.That(authorityType.GetProperty("StateVersion").GetValue(authority), Is.EqualTo(3));
            Assert.That(authorityType.GetProperty("ActiveNodeName").GetValue(authority), Is.EqualTo("02服务器系统安装"));
            Assert.That(authorityType.GetProperty("ActiveTopicName").GetValue(authority), Is.EqualTo("ip"));
        }

        [UnityTest]
        public IEnumerator ObjectClaims_ContentionAllowsParallelDifferentObjects_AndCleansOnDisconnect()
        {
            Type authorityType = FindType("Bpf.Networking.BpfCollaborationAuthority");
            object authority = Activator.CreateInstance(authorityType);
            PropertyInfo claimsProperty = authorityType.GetProperty("Claims",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo claimsField = authorityType.GetField("Claims",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(claimsProperty != null || claimsField != null, Is.True, "Claims 成员缺失");
            object claims = claimsProperty != null ? claimsProperty.GetValue(authority) : claimsField.GetValue(authority);
            Type claimsType = claims.GetType();
            MethodInfo tryAcquire = claimsType.GetMethod("TryAcquire");
            MethodInfo release = claimsType.GetMethod("Release");
            Assert.That(tryAcquire, Is.Not.Null);

            object[] a1 = { "03SingleplayerScene/grab-a", 1UL, 0UL };
            Assert.That((bool)tryAcquire.Invoke(claims, a1), Is.True, "Client A 先到先占成功");
            object[] bSame = { "03SingleplayerScene/grab-a", 2UL, 0UL };
            Assert.That((bool)tryAcquire.Invoke(claims, bSame), Is.False, "同一对象已被 A 占用");
            Assert.That((ulong)bSame[2], Is.EqualTo(1UL));

            yield return null;

            // 在不同对象上，B 可与 A 并行占用，不需要等待 A 释放。
            object[] bOther = { "03SingleplayerScene/grab-b", 2UL, 0UL };
            Assert.That((bool)tryAcquire.Invoke(claims, bOther), Is.True);
            Assert.That((bool)release.Invoke(claims, new object[] { "03SingleplayerScene/grab-a", 2UL }),
                Is.False, "非持有者不能释放");
            Assert.That((bool)release.Invoke(claims, new object[] { "03SingleplayerScene/grab-a", 1UL }),
                Is.True);
            Assert.That((bool)tryAcquire.Invoke(claims, new object[] { "03SingleplayerScene/grab-a", 2UL, 0UL }),
                Is.True, "释放后其他成员可接管");

            yield return null;

            authorityType.GetMethod("OnClientDisconnected").Invoke(authority, new object[] { 2UL });
            Assert.That((bool)release.Invoke(claims, new object[] { "03SingleplayerScene/grab-b", 1UL }),
                Is.True, "断线清理后 B 的占用已释放，A 无需释放不存在的占用");
            Assert.That((bool)tryAcquire.Invoke(claims, new object[] { "03SingleplayerScene/grab-b", 1UL, 0UL }),
                Is.True);
        }

        [UnityTest]
        public IEnumerator SnapshotChunks_ReassembleInPlayMode_AndApplyInOrder()
        {
            Type jsonType = FindType("Bpf.Networking.BpfCollabJson");
            Type chunkerType = FindType("Bpf.Networking.BpfSnapshotChunker");
            Type assemblerType = FindType("Bpf.Networking.BpfSnapshotAssembler");
            Type payloadType = FindType("Bpf.Networking.BpfCollaborationStatePayload");
            Assert.That(chunkerType, Is.Not.Null);
            Assert.That(assemblerType, Is.Not.Null);
            Assert.That(payloadType, Is.Not.Null);

            Dictionary<string, string> states = new Dictionary<string, string>
            {
                ["02服务器系统安装|M02"] = MakeLongJson("M02", 700),
                ["05划线贴码|M05"] = MakeLongJson("M05", 700),
                ["06货架安装|M06"] = MakeLongJson("M06", 700),
                ["07播种墙安装|M07"] = MakeLongJson("M07", 700),
                ["08充电桩安装|M08"] = MakeLongJson("M08", 700),
                ["09机器人入场|M09"] = MakeLongJson("M09", 700),
                ["10货架入场|M10"] = MakeLongJson("M10", 700),
                ["11流程测试|M11"] = MakeLongJson("M11", 700),
            };
            string flat = (string)jsonType.GetMethod("Serialize")
                .Invoke(null, new object[] { states });
            List<string> chunks = (List<string>)chunkerType.GetMethod("Split")
                .Invoke(null, new object[] { flat, 3000 });
            Assert.That(chunks.Count, Is.GreaterThan(1));

            object assembler = Activator.CreateInstance(assemblerType);
            MethodInfo collect = assemblerType.GetMethod("Collect");
            Assert.That(collect, Is.Not.Null);

            yield return null;

            // 逆序投递分片，只有最后补齐 index 0 时才返回完整 JSON。
            object[] args = new object[4];
            for (int i = chunks.Count - 1; i >= 0; i--)
            {
                object part = CreateSnapshotPart(payloadType, "pm-snap", i, chunks.Count, chunks[i]);
                args[0] = part;
                bool done = (bool)collect.Invoke(assembler, args);
                Assert.That(done, Is.EqualTo(i == 0), "分片 " + i + " 完成标志错误");
                if (i == 0)
                {
                    Assert.That(args[1], Is.EqualTo("pm-snap"));
                    Assert.That(args[3], Is.EqualTo(flat));
                }

                yield return null;
            }

            Dictionary<string, string> parsed = (Dictionary<string, string>)jsonType.GetMethod("Parse")
                .Invoke(null, new object[] { flat });
            Assert.That(parsed.Count, Is.EqualTo(states.Count));
            foreach (KeyValuePair<string, string> pair in states)
            {
                Assert.That(parsed[pair.Key], Is.EqualTo(pair.Value));
            }
        }

        private static string MakeLongJson(string module, int payloadLength)
        {
            return "{\"module\":\"" + module + "\",\"payload\":\"" +
                   new string('x', payloadLength) + "\",\"step\":\"2\"}";
        }

        private static object CreateSnapshotPart(Type payloadType, string snapshotId, int index, int count, string chunk)
        {
            object payload = Activator.CreateInstance(payloadType);
            SetField(payloadType, payload, "stateVersion", 7);
            SetFixedStringField(payloadType, payload, "snapshotId", snapshotId);
            SetField(payloadType, payload, "snapshotIndex", index);
            SetField(payloadType, payload, "snapshotCount", count);
            SetFixedStringField(payloadType, payload, "nodeName", "05划线贴码");
            SetFixedStringField(payloadType, payload, "moduleKey", "modules");
            SetFixedStringField(payloadType, payload, "stateJson", chunk);
            SetField(payloadType, payload, "isSnapshotPart", true);
            return payload;
        }

        private static object CreateEnvelope(Type envelopeType, Type operationType,
            ulong senderClientId, uint requestSeq, int expectedStateVersion,
            string operationName, string actionKey, string nodeName, string topicName, int stepIndex,
            string specialState)
        {
            object envelope = Activator.CreateInstance(envelopeType);
            SetField(envelopeType, envelope, "SenderClientId", senderClientId);
            SetField(envelopeType, envelope, "RequestSeq", requestSeq);
            SetField(envelopeType, envelope, "ExpectedStateVersion", expectedStateVersion);
            SetField(envelopeType, envelope, "Operation", Enum.Parse(operationType, operationName));
            SetField(envelopeType, envelope, "ActionKey", actionKey);
            SetField(envelopeType, envelope, "NodeName", nodeName);
            SetField(envelopeType, envelope, "TopicName", topicName);
            SetField(envelopeType, envelope, "StepIndex", stepIndex);
            SetField(envelopeType, envelope, "InputData", string.Empty);
            SetField(envelopeType, envelope, "SpecialState", specialState);
            return envelope;
        }

        private static Delegate BuildAcceptAllExecutor(Type envelopeType, Type resultType, Action onExecuted)
        {
            Type delegateType = typeof(Func<,>).MakeGenericType(envelopeType, resultType);
            ParameterExpression parameter = Expression.Parameter(envelopeType, "request");
            ParameterExpression result = Expression.Variable(resultType, "result");
            FieldInfo acceptedField = resultType.GetField("Accepted");
            FieldInfo stateChangedField = resultType.GetField("StateChanged");
            Assert.That(acceptedField, Is.Not.Null);
            Assert.That(stateChangedField, Is.Not.Null);
            Expression body = Expression.Block(
                new[] { result },
                Expression.Assign(result, Expression.Default(resultType)),
                Expression.Assign(Expression.Field(result, acceptedField), Expression.Constant(true)),
                Expression.Assign(Expression.Field(result, stateChangedField), Expression.Constant(true)),
                Expression.Invoke(Expression.Constant(onExecuted)),
                result);
            return Expression.Lambda(delegateType, body, parameter).Compile();
        }

        private static void SetField(Type type, object target, string fieldName, object value)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic |
                                                       BindingFlags.Instance);
            Assert.That(field, Is.Not.Null, type.Name + "." + fieldName + " missing");
            field.SetValue(target, value);
        }

        private static void SetFixedStringField(Type type, object target, string fieldName, string value)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic |
                                                       BindingFlags.Instance);
            Assert.That(field, Is.Not.Null, type.Name + "." + fieldName + " missing");
            object fixedString = Activator.CreateInstance(field.FieldType, new object[] { value });
            field.SetValue(target, fixedString);
        }

        private static object GetField(Type type, object target, string fieldName)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic |
                                                       BindingFlags.Instance);
            Assert.That(field, Is.Not.Null, type.Name + "." + fieldName + " missing");
            return field.GetValue(target);
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(fullName, false);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }
    }
}
