using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking.Tests
{
    /// <summary>协议 v5 载荷序列化与协作范围划分。</summary>
    [TestFixture]
    public sealed class BpfCollaborationProtocolTests
    {
        [Test]
        public void ProtocolVersion_IsFive_AndScopeSplitsLegacyExcludedAndSupported()
        {
            Assert.AreEqual(5, BpfLanNetworkSettings.CurrentProtocolVersion);
            Assert.AreEqual(8, BpfCollaborationScope.AllSupportedNodes.Count);
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M02));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M05));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M06));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M07));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M08));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M09));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M10));
            Assert.IsTrue(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.M11));

            Assert.IsFalse(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.LegacyM01));
            Assert.IsTrue(BpfCollaborationScope.IsLegacyOnlyNode(BpfCollaborationScope.LegacyM01));
            Assert.IsFalse(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.ExcludedM03));
            Assert.IsFalse(BpfCollaborationScope.IsSupportedNode(BpfCollaborationScope.ExcludedM04));
            Assert.IsTrue(BpfCollaborationScope.IsExcludedNode(BpfCollaborationScope.ExcludedM03));
            Assert.IsTrue(BpfCollaborationScope.IsExcludedNode(BpfCollaborationScope.ExcludedM04));
            Assert.IsFalse(BpfCollaborationScope.IsSupportedNode("unknown"));
        }

        [Test]
        public void InteractionRequestPayload_RoundTripsAllV5Fields()
        {
            BpfInteractionRequestPayload payload = new BpfInteractionRequestPayload
            {
                clientId = 7,
                id = new BpfObjectId("03SingleplayerScene", "A.目标", "根/对象", 12),
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M02),
                topicName = BpfCollabText.To64("IP配置"),
                stepIndex = 2,
                targetPath = BpfCollabText.To512("02服务器系统安装/IP配置/确定"),
                requestSeq = 42,
                expectedStateVersion = 9,
                operation = (byte)BpfOperationKind.TextInput,
                actionKey = BpfCollabText.To64("InputForm"),
                inputData = BpfCollabText.To512("{\"field0\":\"192.168.1.10\"}"),
                specialState = BpfCollabText.To2048("{\"form\":\"ip\"}"),
            };

            BpfInteractionRequestPayload read = RoundTrip(payload);
            Assert.AreEqual(7UL, read.clientId);
            Assert.AreEqual(payload.id, read.id);
            Assert.AreEqual(BpfCollaborationScope.M02, read.nodeName.ToString());
            Assert.AreEqual("IP配置", read.topicName.ToString());
            Assert.AreEqual(2, read.stepIndex);
            Assert.AreEqual("02服务器系统安装/IP配置/确定", read.targetPath.ToString());
            Assert.AreEqual(42u, read.requestSeq);
            Assert.AreEqual(9, read.expectedStateVersion);
            Assert.AreEqual((byte)BpfOperationKind.TextInput, read.operation);
            Assert.AreEqual("InputForm", read.actionKey.ToString());
            Assert.AreEqual("{\"field0\":\"192.168.1.10\"}", read.inputData.ToString());
            Assert.AreEqual("{\"form\":\"ip\"}", read.specialState.ToString());
        }

        [Test]
        public void TopicStatePayload_RoundTripsFormAndSpecialState()
        {
            BpfTopicStatePayload payload = new BpfTopicStatePayload
            {
                epoch = 3,
                stepIndex = 4,
                haveScore = 2,
                errorNum = 1,
                isSubmit = true,
                topicName = BpfCollabText.To64("输入校验"),
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M02),
                selection = BpfCollabText.To512("A|B"),
                stateVersion = 11,
                isSnapshot = true,
                formValues = BpfCollabText.To512("{\"field0\":\"10.0.0.1\"}"),
                specialState = BpfCollabText.To2048("{\"error\":\"invalid_ip\"}"),
            };

            BpfTopicStatePayload read = RoundTrip(payload);
            Assert.AreEqual(3, read.epoch);
            Assert.AreEqual(4, read.stepIndex);
            Assert.AreEqual(2, read.haveScore);
            Assert.AreEqual(1, read.errorNum);
            Assert.IsTrue(read.isSubmit);
            Assert.AreEqual("输入校验", read.topicName.ToString());
            Assert.AreEqual(BpfCollaborationScope.M02, read.nodeName.ToString());
            Assert.AreEqual("A|B", read.selection.ToString());
            Assert.AreEqual(11, read.stateVersion);
            Assert.IsTrue(read.isSnapshot);
            Assert.AreEqual("{\"field0\":\"10.0.0.1\"}", read.formValues.ToString());
            Assert.AreEqual("{\"error\":\"invalid_ip\"}", read.specialState.ToString());
        }

        [Test]
        public void BusinessResultAndCollaborationState_RoundTrip()
        {
            BpfBusinessResultPayload result = new BpfBusinessResultPayload
            {
                requestSeq = 15,
                operation = (byte)BpfOperationKind.ModuleAction,
                accepted = true,
                stateVersion = 8,
                reason = BpfCollabText.To128("validation_failed:ip"),
                authoritativeState = BpfCollabText.To4096("{\"ok\":\"1\"}"),
            };
            BpfBusinessResultPayload readResult = RoundTrip(result);
            Assert.AreEqual(15u, readResult.requestSeq);
            Assert.AreEqual((byte)BpfOperationKind.ModuleAction, readResult.operation);
            Assert.IsTrue(readResult.accepted);
            Assert.AreEqual(8, readResult.stateVersion);
            Assert.AreEqual("validation_failed:ip", readResult.reason.ToString());
            Assert.AreEqual("{\"ok\":\"1\"}", readResult.authoritativeState.ToString());

            BpfCollaborationStatePayload state = new BpfCollaborationStatePayload
            {
                stateVersion = 9,
                snapshotId = BpfCollabText.To64("snap-1"),
                snapshotIndex = 1,
                snapshotCount = 3,
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M08),
                moduleKey = BpfCollabText.To64("M08"),
                stateJson = BpfCollabText.To4096("{\"a\":\"1\"}"),
                isSnapshotPart = true,
            };
            BpfCollaborationStatePayload readState = RoundTrip(state);
            Assert.AreEqual(9, readState.stateVersion);
            Assert.AreEqual("snap-1", readState.snapshotId.ToString());
            Assert.AreEqual(1, readState.snapshotIndex);
            Assert.AreEqual(3, readState.snapshotCount);
            Assert.AreEqual(BpfCollaborationScope.M08, readState.nodeName.ToString());
            Assert.AreEqual("M08", readState.moduleKey.ToString());
            Assert.AreEqual("{\"a\":\"1\"}", readState.stateJson.ToString());
            Assert.IsTrue(readState.isSnapshotPart);
        }

        [Test]
        public void RackAndInteractivePayloads_RoundTripV5RequestFields()
        {
            BpfRackSpawnRequestPayload spawn = new BpfRackSpawnRequestPayload
            {
                requestId = 5,
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M06),
                topicName = BpfCollabText.To64("货架安装"),
                itemKey = BpfCollabText.To64("shelf-a"),
                stepIndex = 1,
                tool = true,
                requestSeq = 21,
                expectedStateVersion = 4,
                actionKey = BpfCollabText.To64("M06|RackSpawn|shelf-a"),
            };
            BpfRackSpawnRequestPayload readSpawn = RoundTrip(spawn);
            Assert.AreEqual(5UL, readSpawn.requestId);
            Assert.AreEqual(BpfCollaborationScope.M06, readSpawn.nodeName.ToString());
            Assert.AreEqual("shelf-a", readSpawn.itemKey.ToString());
            Assert.AreEqual(21u, readSpawn.requestSeq);
            Assert.AreEqual(4, readSpawn.expectedStateVersion);
            Assert.AreEqual("M06|RackSpawn|shelf-a", readSpawn.actionKey.ToString());

            BpfRackPlacementRequestPayload placement = new BpfRackPlacementRequestPayload
            {
                runtimeInstanceId = 99,
                id = new BpfObjectId("03SingleplayerScene", "shelf-a", "", 99),
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M07),
                topicName = BpfCollabText.To64("播种墙安装"),
                stepIndex = 2,
                requestSeq = 22,
                expectedStateVersion = 5,
                actionKey = BpfCollabText.To64("M07|RackPlacement"),
            };
            BpfRackPlacementRequestPayload readPlacement = RoundTrip(placement);
            Assert.AreEqual(99UL, readPlacement.runtimeInstanceId);
            Assert.AreEqual(BpfCollaborationScope.M07, readPlacement.nodeName.ToString());
            Assert.AreEqual(22u, readPlacement.requestSeq);
            Assert.AreEqual("M07|RackPlacement", readPlacement.actionKey.ToString());

            BpfInteractiveRequestPayload interactive = new BpfInteractiveRequestPayload
            {
                clientId = 2,
                id = new BpfObjectId("03SingleplayerScene", "grab-a", "", 7),
                grab = true,
                requestSeq = 23,
                expectedStateVersion = 6,
                actionKey = BpfCollabText.To64("Grab"),
            };
            BpfInteractiveRequestPayload readInteractive = RoundTrip(interactive);
            Assert.AreEqual(23u, readInteractive.requestSeq);
            Assert.AreEqual(6, readInteractive.expectedStateVersion);
            Assert.AreEqual("Grab", readInteractive.actionKey.ToString());
            Assert.IsTrue(readInteractive.grab);
        }

        [Test]
        public void CollabJson_RoundTripsEscapedStringsAndHelpers()
        {
            string json = BpfCollabJson.FromPairs(
                "ip", "192.168.1.10",
                "msg", "错误\"引号\"\\反斜杠\n换行",
                "count", "3",
                "done", "true");
            Dictionary<string, string> map = BpfCollabJson.Parse(json);
            Assert.AreEqual("192.168.1.10", map["ip"]);
            Assert.AreEqual("错误\"引号\"\\反斜杠\n换行", map["msg"]);
            Assert.AreEqual(3, BpfCollabJson.GetInt(map, "count", 0));
            Assert.IsTrue(BpfCollabJson.GetBool(map, "done", false));
            Assert.AreEqual("fallback", BpfCollabJson.Get(map, "missing", "fallback"));
            Assert.AreEqual(0, BpfCollabJson.Parse(null).Count);
            Assert.AreEqual(0, BpfCollabJson.Parse("not json").Count);
        }

        [Test]
        public void CollabText_ClampsUtf8WithoutSplittingCharacters()
        {
            string text = new string('中', 40); // 120 bytes
            string clamped = BpfCollabText.Clamp(text, 60);
            Assert.AreEqual(20, clamped.Length);
            Assert.AreEqual(60, System.Text.Encoding.UTF8.GetByteCount(clamped));

            string shortText = "abc";
            Assert.AreEqual("abc", BpfCollabText.Clamp(shortText, 60));
            Assert.AreEqual(string.Empty, BpfCollabText.Clamp(null, 60));
        }

        private static T RoundTrip<T>(T payload) where T : struct, INetworkSerializable
        {
            using (FastBufferWriter writer = new FastBufferWriter(16384, Allocator.Temp))
            {
                writer.WriteNetworkSerializable(payload);
                byte[] bytes = writer.ToArray();
                using (FastBufferReader reader = new FastBufferReader(bytes, Allocator.Temp))
                {
                    reader.ReadNetworkSerializable(out T read);
                    return read;
                }
            }
        }
    }

    /// <summary>纯 C# 权威状态机：校验、排序、去重、版本、对象仲裁、快照分片。</summary>
    [TestFixture]
    public sealed class BpfCollaborationAuthorityTests
    {
        [Test]
        public void FlowNavigation_RequiresExactStateVersion_AndRejectsStaleStep()
        {
            LoopbackSession session = new LoopbackSession();
            BpfRequestOutcome hostSwitch = session.Submit(0, BpfOperationKind.FlowNavigate, "SelectModule",
                special: BpfCollabJson.FromPairs("flow", "SelectModule",
                    "targetNode", BpfCollaborationScope.M05, "targetTopic", "划线"));
            Assert.IsTrue(hostSwitch.Accepted, hostSwitch.ToString());
            Assert.AreEqual(BpfCollaborationScope.M05, session.HostTopic.nodeName);
            Assert.AreEqual(1, session.HostAuthority.StateVersion);

            // Client A 仍停留在旧版本（模拟未收到广播）：全局流程请求必须被拒。
            BpfRequestOutcome staleVersion = session.Submit(1, BpfOperationKind.FlowNavigate, "SelectTopic",
                expectedVersionOverride: 0,
                special: BpfCollabJson.FromPairs("flow", "SelectTopic",
                    "targetNode", BpfCollaborationScope.M05, "targetTopic", "贴码"));
            Assert.IsFalse(staleVersion.Accepted);
            StringAssert.Contains("state_version_mismatch", staleVersion.Reason);

            // 当前版本 + 旧节点上下文：拒绝。
            BpfRequestOutcome staleNode = session.Submit(1, BpfOperationKind.ChoiceSelect, "A",
                nodeOverride: BpfCollaborationScope.M02);
            Assert.IsFalse(staleNode.Accepted);
            Assert.AreEqual("stale_node_context", staleNode.Reason);

            // 当前节点但旧步骤：拒绝。
            session.Submit(1, BpfOperationKind.ButtonSubmit, "Submit", inputData: "ok");
            Assert.AreEqual(1, session.HostTopic.stepIndex);
            BpfRequestOutcome staleStep = session.Submit(1, BpfOperationKind.ChoiceSelect, "A",
                stepOverride: 0);
            Assert.IsFalse(staleStep.Accepted);
            Assert.AreEqual("stale_step_context", staleStep.Reason);

            // 正确上下文被接受并全员广播收敛。
            BpfRequestOutcome ok = session.Submit(1, BpfOperationKind.ChoiceSelect, "A");
            Assert.IsTrue(ok.Accepted, ok.ToString());
            session.AssertConverged();
        }

        [Test]
        public void RequestSeq_DeduplicatesPerSender_AndRejectsStaleSequence()
        {
            LoopbackSession session = new LoopbackSession();
            int before = session.ExecutorCalls;
            BpfRequestOutcome first = session.Submit(1, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "10.0.0.2"), seqOverride: 10);
            Assert.IsTrue(first.Accepted, first.ToString());
            int callsAfterFirst = session.ExecutorCalls;
            Assert.AreEqual(before + 1, callsAfterFirst);

            // 同一发送者重复序号：返回同一结果，不重复执行，不递增版本。
            BpfRequestOutcome duplicate = session.Submit(1, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "10.0.0.3"), seqOverride: 10,
                expectedVersionOverride: 0);
            Assert.IsTrue(duplicate.IsDuplicate);
            Assert.AreEqual(first.Accepted, duplicate.Accepted);
            Assert.AreEqual(first.StateVersion, duplicate.StateVersion);
            Assert.IsFalse(duplicate.StateChanged);
            Assert.AreEqual(callsAfterFirst, session.ExecutorCalls);
            Assert.AreEqual("10.0.0.2", BpfCollabJson.Get(session.HostTopic.formValues, "field0", string.Empty));

            // 落后且未保留的序号：判过期。
            BpfRequestOutcome staleSeq = session.Submit(1, BpfOperationKind.TextInput, "InputForm",
                inputData: "x", seqOverride: 9);
            Assert.IsFalse(staleSeq.Accepted);
            Assert.IsTrue(staleSeq.IsStale);
            Assert.AreEqual("stale_request_seq", staleSeq.Reason);
            Assert.AreEqual(callsAfterFirst, session.ExecutorCalls);

            // 不同发送者各自维护序号空间：B 也使用 10 不视为重复。
            BpfRequestOutcome otherSender = session.Submit(2, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "10.0.0.3"), seqOverride: 10);
            Assert.IsTrue(otherSender.Accepted, otherSender.ToString());
            Assert.IsFalse(otherSender.IsDuplicate);
            Assert.AreEqual(callsAfterFirst + 1, session.ExecutorCalls);

            // 自报 clientId 不参与权限/去重：A 断连重连后旧窗口清空，可重新从序号开始。
            session.HostAuthority.OnClientReconnected(1);
            BpfRequestOutcome afterReconnect = session.Submit(1, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "10.0.0.4"), seqOverride: 1);
            Assert.IsTrue(afterReconnect.Accepted, afterReconnect.ToString());
            Assert.IsFalse(afterReconnect.IsDuplicate);
        }

        [Test]
        public void SameObjectContention_IsFirstComeFirstServed_AndDifferentObjectsRunInParallel()
        {
            LoopbackSession session = new LoopbackSession();
            BpfObjectId objA = new BpfObjectId("03SingleplayerScene", "grab-a");
            BpfObjectId objB = new BpfObjectId("03SingleplayerScene", "grab-b");

            BpfRequestOutcome aGrab = session.Submit(1, BpfOperationKind.Grab, "Grab", objA);
            Assert.IsTrue(aGrab.Accepted, aGrab.ToString());
            BpfRequestOutcome bSame = session.Submit(2, BpfOperationKind.Grab, "Grab", objA);
            Assert.IsFalse(bSame.Accepted);
            Assert.AreEqual("object_busy", bSame.Reason);

            // B 未收到 A 的最新版本，仍可并行抓取另一个对象。
            BpfRequestOutcome bOther = session.Submit(2, BpfOperationKind.Grab, "Grab", objB,
                expectedVersionOverride: 0);
            Assert.IsTrue(bOther.Accepted, bOther.ToString());
            Assert.IsTrue(session.HostAuthority.Claims.IsHeldByOther(objA.ToString(), 2));
            Assert.IsTrue(session.HostAuthority.Claims.IsHeldByOther(objB.ToString(), 1));

            BpfRequestOutcome wrongRelease = session.Submit(2, BpfOperationKind.Release, "Release", objA);
            Assert.IsFalse(wrongRelease.Accepted);
            Assert.AreEqual("not_claim_owner", wrongRelease.Reason);

            BpfRequestOutcome aRelease = session.Submit(1, BpfOperationKind.Release, "Release", objA);
            Assert.IsTrue(aRelease.Accepted, aRelease.ToString());
            BpfRequestOutcome bRetake = session.Submit(2, BpfOperationKind.Release, "Release", objA);
            Assert.IsFalse(bRetake.Accepted);
            BpfRequestOutcome bClaim = session.Submit(2, BpfOperationKind.Grab, "Grab", objA);
            Assert.IsTrue(bClaim.Accepted, bClaim.ToString());
            Assert.AreEqual(2UL, session.LastExecutedSender);
            session.AssertConverged();
        }

        [Test]
        public void DifferentObjectsAndModuleActions_DoNotRequireExactVersion_LatePacketsStillRejected()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(0, BpfCollaborationScope.M09);
            int versionAtStart = session.HostAuthority.StateVersion;

            BpfRequestOutcome moveA = session.Submit(1, BpfOperationKind.ModuleAction, "M09|RobotMove",
                inputData: BpfCollabJson.FromPairs("x", "1", "y", "0", "z", "0"),
                expectedVersionOverride: versionAtStart);
            Assert.IsTrue(moveA.Accepted, moveA.ToString());
            Assert.Greater(moveA.StateVersion, versionAtStart);

            // B 用同一旧版本操作同一模块的不同业务命令（机器人继续移动），仍并行接受。
            BpfRequestOutcome moveB = session.Submit(2, BpfOperationKind.ModuleAction, "M09|RobotMove",
                inputData: BpfCollabJson.FromPairs("x", "2", "y", "0", "z", "0"),
                expectedVersionOverride: versionAtStart);
            Assert.IsTrue(moveB.Accepted, moveB.ToString());
            Assert.AreEqual("2", BpfCollabJson.Get(
                session.HostModuleStates["09机器人入场|M09"], "x", string.Empty));

            // 模块动作按模块内部顺序校验：跳过顺序的检查点即便又老版本也由业务拒绝。
            BpfRequestOutcome cp0 = session.Submit(1, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "1"), expectedVersionOverride: versionAtStart);
            Assert.IsFalse(cp0.Accepted);
            Assert.AreEqual("checkpoint_out_of_order", cp0.Reason);
            BpfRequestOutcome cpOk = session.Submit(1, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "0"));
            Assert.IsTrue(cpOk.Accepted, cpOk.ToString());
            session.AssertConverged();

            // 必须严格版本的输入操作使用旧版本则被权威拒绝。
            BpfRequestOutcome staleInput = session.Submit(2, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "x"), expectedVersionOverride: versionAtStart);
            Assert.IsFalse(staleInput.Accepted);
            StringAssert.Contains("state_version_mismatch", staleInput.Reason);
        }

        [Test]
        public void ScopeAndPhaseGuards_RejectOutOfScopeAndNonPlaying()
        {
            LoopbackSession session = new LoopbackSession();
            BpfRequestEnvelope envelope = new BpfRequestEnvelope
            {
                SenderClientId = 1,
                RequestSeq = 1,
                ExpectedStateVersion = session.HostAuthority.StateVersion,
                Operation = BpfOperationKind.ModuleAction,
                ActionKey = "M02|SummonUsb",
                NodeName = BpfCollaborationScope.M02,
                TopicName = "ip",
                StepIndex = 0,
            };

            BpfRequestOutcome notPlaying = session.HostAuthority.EvaluateAndExecute(
                envelope, false, _ => BpfAuthorityExecutionResult.Ok());
            Assert.IsFalse(notPlaying.Accepted);
            Assert.AreEqual("not_playing", notPlaying.Reason);

            envelope.RequestSeq = 2;
            envelope.NodeName = BpfCollaborationScope.LegacyM01;
            Assert.AreEqual("legacy_node_out_of_scope",
                session.HostAuthority.EvaluateAndExecute(envelope, true, _ => BpfAuthorityExecutionResult.Ok()).Reason);
            envelope.RequestSeq = 3;
            envelope.NodeName = BpfCollaborationScope.ExcludedM03;
            Assert.AreEqual("excluded_node_out_of_scope",
                session.HostAuthority.EvaluateAndExecute(envelope, true, _ => BpfAuthorityExecutionResult.Ok()).Reason);
            envelope.RequestSeq = 4;
            envelope.NodeName = "99未知节点";
            Assert.AreEqual("unsupported_node",
                session.HostAuthority.EvaluateAndExecute(envelope, true, _ => BpfAuthorityExecutionResult.Ok()).Reason);
        }

        [Test]
        public void SnapshotChunking_ReassemblesOutOfOrder_AndIsolatesIncompleteSnapshots()
        {
            Dictionary<string, string> moduleStates = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] nodes =
            {
                BpfCollaborationScope.M02, BpfCollaborationScope.M05,
                BpfCollaborationScope.M06, BpfCollaborationScope.M07,
                BpfCollaborationScope.M08, BpfCollaborationScope.M09,
                BpfCollaborationScope.M10, BpfCollaborationScope.M11,
            };
            string[] modules = { "M02", "M05", "M06", "M07", "M08", "M09", "M10", "M11" };
            for (int i = 0; i < nodes.Length; i++)
            {
                moduleStates[nodes[i] + "|" + modules[i]] = BpfCollabJson.FromPairs(
                    "seq", i.ToString(),
                    "payload", new string('x', 700),
                    "step", "3",
                    "done", "1");
            }

            string flat = BpfCollabJson.Serialize(moduleStates);
            List<string> chunks = BpfSnapshotChunker.Split(flat, 3000);
            Assert.Greater(chunks.Count, 1);
            Assert.AreEqual(flat, string.Concat(chunks));

            BpfSnapshotAssembler assembler = new BpfSnapshotAssembler();
            for (int i = chunks.Count - 1; i >= 1; i--)
            {
                BpfCollaborationStatePayload part = MakePart("snapshot-a", i, chunks.Count, chunks[i]);
                string id;
                string moduleKey;
                string json;
                Assert.IsFalse(assembler.Collect(part, out id, out moduleKey, out json));
            }

            // 另一个未完成的快照与当前快照交错到达，不能互相污染。
            BpfCollaborationStatePayload other = MakePart("snapshot-b", 0, 2, "{\"other\":\"1\"}");
            string ignoredId;
            string ignoredKey;
            string ignoredJson;
            Assert.IsFalse(assembler.Collect(other, out ignoredId, out ignoredKey, out ignoredJson));

            string completeId;
            string completeKey;
            string completeJson;
            bool done = assembler.Collect(MakePart("snapshot-a", 0, chunks.Count, chunks[0]),
                out completeId, out completeKey, out completeJson);
            Assert.IsTrue(done);
            Assert.AreEqual("snapshot-a", completeId);
            Assert.AreEqual(flat, completeJson);
            Dictionary<string, string> parsed = BpfCollabJson.Parse(completeJson);
            Assert.AreEqual(moduleStates.Count, parsed.Count);
            foreach (KeyValuePair<string, string> pair in moduleStates)
            {
                Assert.AreEqual(pair.Value, parsed[pair.Key]);
            }

            // 已消费的快照不会重复返回；计数冲突的快照会被丢弃。
            Assert.IsFalse(assembler.Collect(MakePart("snapshot-a", 0, chunks.Count, chunks[0]),
                out ignoredId, out ignoredKey, out ignoredJson));
            Assert.IsFalse(assembler.Collect(MakePart("snapshot-c", 0, 2, "a"),
                out ignoredId, out ignoredKey, out ignoredJson));
            Assert.IsFalse(assembler.Collect(MakePart("snapshot-c", 1, 3, "b"),
                out ignoredId, out ignoredKey, out ignoredJson));
            Assert.IsFalse(assembler.Collect(MakePart("snapshot-c", 1, 2, "b"),
                out ignoredId, out ignoredKey, out ignoredJson));
        }

        [Test]
        public void ModuleRegistry_ResolvesActionsAndResetsWithoutUnregistering()
        {
            TestModule module = new TestModule { ModuleKey = "M99", NodeName = BpfCollaborationScope.M02 };
            BpfCollaborationModuleRegistry.Register(module);
            try
            {
                IBpfCollaborativeModule found = BpfCollaborationModuleRegistry.Find(null, "M99");
                Assert.AreSame(module, found);
                found = BpfCollaborationModuleRegistry.FindByActionKey(null, "M99|DoThing");
                Assert.AreSame(module, found);
                Assert.IsNull(BpfCollaborationModuleRegistry.FindByActionKey(null, "M99DoThing"));

                BpfCollaborationModuleRegistry.ResetAll();
                Assert.AreEqual(1, module.ResetCount);
                Assert.AreSame(module, BpfCollaborationModuleRegistry.Find(null, "M99"));
            }
            finally
            {
                BpfCollaborationModuleRegistry.Unregister(module);
            }
        }

        private static BpfCollaborationStatePayload MakePart(string snapshotId, int index, int count, string json)
        {
            return new BpfCollaborationStatePayload
            {
                stateVersion = 5,
                snapshotId = BpfCollabText.To64(snapshotId),
                snapshotIndex = index,
                snapshotCount = count,
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M02),
                moduleKey = BpfCollabText.To64("modules"),
                stateJson = BpfCollabText.To4096(json),
                isSnapshotPart = true,
            };
        }

        private sealed class TestModule : IBpfCollaborativeModule
        {
            public string ModuleKey { get; set; }
            public string NodeName { get; set; }
            public int ResetCount;

            public bool TryHandleAuthorityRequest(in BpfRequestEnvelope request,
                out BpfAuthorityExecutionResult execution)
            {
                execution = BpfAuthorityExecutionResult.Reject("not_implemented");
                return false;
            }

            public string CaptureState()
            {
                return "{}";
            }

            public void ApplyRemoteState(string stateJson, int stateVersion)
            {
            }

            public void OnRoomReset()
            {
                ResetCount++;
            }
        }
    }

    /// <summary>
    /// 三端（Host / Client A / Client B）回环模型：共用同一个 BpfCollaborationAuthority，
    /// 模拟 Host 执行、广播、客户端应用与晚加入/重连快照，验证所有支持模块的共享状态收敛。
    /// </summary>
    internal sealed class LoopbackSession
    {
        public struct TopicModel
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
        }

        private sealed class Endpoint
        {
            public ulong clientId;
            public uint nextSeq;
            public int appliedVersion;
            public TopicModel topic;
            public readonly Dictionary<string, string> modules =
                new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public readonly BpfCollaborationAuthority HostAuthority = new BpfCollaborationAuthority();
        public TopicModel HostTopic;
        public readonly Dictionary<string, string> HostModuleStates =
            new Dictionary<string, string>(StringComparer.Ordinal);
        public int ExecutorCalls;
        public ulong LastExecutedSender;

        private readonly Endpoint[] endpoints;
        private readonly Dictionary<string, ulong> objectClaims = new Dictionary<string, ulong>(StringComparer.Ordinal);

        public LoopbackSession()
        {
            HostTopic = new TopicModel
            {
                nodeName = BpfCollaborationScope.M02,
                topicName = "ip",
                stepIndex = 0,
                selection = string.Empty,
                formValues = "{}",
                specialState = "{}",
            };
            BpfTopicSnapshot snapshot = ToSnapshot(HostTopic);
            HostAuthority.SyncTopicSnapshot(snapshot, false);
            HostAuthority.SyncModuleState(BpfCollaborationScope.M02, "M02",
                "{\"trainingActive\":\"0\",\"ipPage\":\"0\"}", false);

            endpoints = new[]
            {
                new Endpoint { clientId = 0 },
                new Endpoint { clientId = 1 },
                new Endpoint { clientId = 2 },
            };
            Broadcast();
        }

        public BpfRequestOutcome Submit(ulong senderClientId, BpfOperationKind operation, string actionKey,
            BpfObjectId obj = default, string inputData = null, string special = null,
            uint? seqOverride = null, int? expectedVersionOverride = null,
            string nodeOverride = null, string topicOverride = null, int? stepOverride = null)
        {
            Endpoint sender = EndpointFor(senderClientId);
            uint seq = seqOverride ?? ++sender.nextSeq;
            BpfRequestEnvelope envelope = new BpfRequestEnvelope
            {
                SenderClientId = senderClientId,
                ReportedClientId = senderClientId == 1 ? 2UL : senderClientId,
                RequestSeq = seq,
                ExpectedStateVersion = expectedVersionOverride ?? sender.appliedVersion,
                Operation = operation,
                ActionKey = actionKey ?? string.Empty,
                NodeName = nodeOverride ?? HostTopic.nodeName,
                TopicName = topicOverride ?? HostTopic.topicName,
                StepIndex = stepOverride ?? HostTopic.stepIndex,
                ObjectId = obj,
                InputData = inputData ?? string.Empty,
                SpecialState = special ?? string.Empty,
            };

            string pendingModuleKey = null;
            BpfRequestOutcome outcome = HostAuthority.EvaluateAndExecute(envelope, true, request =>
            {
                ExecutorCalls++;
                LastExecutedSender = request.SenderClientId;
                BpfAuthorityExecutionResult result;
                string moduleKey;
                string moduleState;
                if (ExecuteOnHost(request, out result, out moduleKey, out moduleState))
                {
                    if (!string.IsNullOrEmpty(moduleKey))
                    {
                        pendingModuleKey = moduleKey;
                        if (result.Accepted && result.StateChanged)
                        {
                            HostModuleStates[request.NodeName + "|" + moduleKey] = moduleState;
                        }
                    }

                    return result;
                }

                return BpfAuthorityExecutionResult.Reject("unsupported_operation");
            });

            if (outcome.Accepted && outcome.StateChanged)
            {
                if (!string.IsNullOrEmpty(pendingModuleKey))
                {
                    HostAuthority.SyncModuleState(envelope.NodeName, pendingModuleKey,
                        HostModuleStates[envelope.NodeName + "|" + pendingModuleKey], false);
                }

                Broadcast();
            }

            return outcome;
        }

        public void EnterNode(ulong senderClientId, string nodeName, string topicName = null)
        {
            string topic = topicName ?? DefaultTopicFor(nodeName);
            BpfRequestOutcome outcome = Submit(senderClientId, BpfOperationKind.FlowNavigate, "SelectModule",
                special: BpfCollabJson.FromPairs("flow", "SelectModule",
                    "targetNode", nodeName, "targetTopic", topic));
            Assert.IsTrue(outcome.Accepted, "EnterNode " + nodeName + " failed: " + outcome);
        }

        public void AssertConverged()
        {
            for (int i = 0; i < endpoints.Length; i++)
            {
                Endpoint endpoint = endpoints[i];
                Assert.AreEqual(HostAuthority.StateVersion, endpoint.appliedVersion,
                    "client " + endpoint.clientId + " version");
                Assert.AreEqual(HostTopic.nodeName, endpoint.topic.nodeName,
                    "client " + endpoint.clientId + " node");
                Assert.AreEqual(HostTopic.topicName, endpoint.topic.topicName,
                    "client " + endpoint.clientId + " topic");
                Assert.AreEqual(HostTopic.stepIndex, endpoint.topic.stepIndex,
                    "client " + endpoint.clientId + " step");
                Assert.AreEqual(HostTopic.haveScore, endpoint.topic.haveScore,
                    "client " + endpoint.clientId + " score");
                Assert.AreEqual(HostTopic.selection, endpoint.topic.selection,
                    "client " + endpoint.clientId + " selection");
                Assert.AreEqual(HostTopic.formValues, endpoint.topic.formValues,
                    "client " + endpoint.clientId + " form");
                Assert.AreEqual(HostTopic.specialState, endpoint.topic.specialState,
                    "client " + endpoint.clientId + " special");
                Assert.AreEqual(HostModuleStates.Count, endpoint.modules.Count,
                    "client " + endpoint.clientId + " module count");
                foreach (KeyValuePair<string, string> pair in HostModuleStates)
                {
                    string value;
                    Assert.IsTrue(endpoint.modules.TryGetValue(pair.Key, out value),
                        "client " + endpoint.clientId + " missing " + pair.Key);
                    Assert.AreEqual(pair.Value, value, "client " + endpoint.clientId + " " + pair.Key);
                }
            }
        }

        private bool ExecuteOnHost(in BpfRequestEnvelope request, out BpfAuthorityExecutionResult result,
            out string moduleKey, out string moduleState)
        {
            moduleKey = null;
            moduleState = null;
            switch (request.Operation)
            {
                case BpfOperationKind.FlowNavigate:
                    return ExecuteFlow(request, out result);
                case BpfOperationKind.ChoiceSelect:
                    HostTopic.selection = string.IsNullOrEmpty(HostTopic.selection)
                        ? request.ActionKey
                        : HostTopic.selection + "|" + request.ActionKey;
                    HostTopic.haveScore++;
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, HostTopic.selection);
                    return true;
                case BpfOperationKind.ButtonSubmit:
                    if (request.InputData == "bad")
                    {
                        HostTopic.specialState = BpfCollabJson.FromPairs("error", "invalid_form");
                        HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                        result = new BpfAuthorityExecutionResult
                        {
                            Accepted = true,
                            StateChanged = true,
                            Reason = "validation_failed:invalid_form",
                            AuthoritativeState = HostTopic.specialState,
                        };
                        return true;
                    }

                    HostTopic.isSubmit = true;
                    HostTopic.stepIndex++;
                    HostTopic.haveScore++;
                    HostTopic.errorNum = 0;
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, HostTopic.specialState);
                    return true;
                case BpfOperationKind.TextInput:
                    HostTopic.formValues = request.InputData ?? "{}";
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, HostTopic.formValues);
                    return true;
                case BpfOperationKind.Grab:
                    return ExecuteGrab(request, out result);
                case BpfOperationKind.Release:
                    return ExecuteRelease(request, out result);
                case BpfOperationKind.ModuleAction:
                    return ExecuteModuleAction(request, out result, out moduleKey, out moduleState);
                case BpfOperationKind.ModuleComplete:
                    return ExecuteModuleComplete(request, out result);
                default:
                    result = BpfAuthorityExecutionResult.Reject("unsupported_operation");
                    return false;
            }
        }

        private bool ExecuteFlow(in BpfRequestEnvelope request, out BpfAuthorityExecutionResult result)
        {
            Dictionary<string, string> special = BpfCollabJson.Parse(request.SpecialState);
            string targetNode = BpfCollabJson.Get(special, "targetNode", string.Empty);
            string targetTopic = BpfCollabJson.Get(special, "targetTopic", string.Empty);
            switch (request.ActionKey)
            {
                case "SelectModule":
                    if (!BpfCollaborationScope.IsSupportedNode(targetNode))
                    {
                        result = BpfAuthorityExecutionResult.Reject("target_node_out_of_scope");
                        return true;
                    }

                    HostTopic = new TopicModel
                    {
                        nodeName = targetNode,
                        topicName = string.IsNullOrEmpty(targetTopic) ? DefaultTopicFor(targetNode) : targetTopic,
                        stepIndex = 0,
                        selection = string.Empty,
                        formValues = "{}",
                        specialState = "{}",
                    };
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, targetNode + "/" + HostTopic.topicName);
                    return true;
                case "SelectTopic":
                    if (string.IsNullOrEmpty(targetTopic))
                    {
                        result = BpfAuthorityExecutionResult.Reject("target_topic_missing");
                        return true;
                    }

                    if (!string.IsNullOrEmpty(targetNode) &&
                        !string.Equals(targetNode, HostTopic.nodeName, StringComparison.Ordinal))
                    {
                        result = BpfAuthorityExecutionResult.Reject("flow_context_mismatch");
                        return true;
                    }

                    HostTopic.topicName = targetTopic;
                    HostTopic.stepIndex = 0;
                    HostTopic.selection = string.Empty;
                    HostTopic.formValues = "{}";
                    HostTopic.specialState = "{}";
                    HostTopic.isSubmit = false;
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, HostTopic.nodeName + "/" + targetTopic);
                    return true;
                case "NextTopic":
                    if (!HostTopic.isSubmit)
                    {
                        result = BpfAuthorityExecutionResult.Reject("not_submitted");
                        return true;
                    }

                    HostTopic.stepIndex++;
                    HostTopic.isSubmit = false;
                    HostTopic.selection = string.Empty;
                    HostTopic.formValues = "{}";
                    HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    result = BpfAuthorityExecutionResult.Ok(true, HostTopic.topicName);
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_flow_action");
                    return true;
            }
        }

        private bool ExecuteGrab(in BpfRequestEnvelope request, out BpfAuthorityExecutionResult result)
        {
            string key = request.ObjectId.ToString();
            ulong owner;
            if (objectClaims.TryGetValue(key, out owner) && owner != request.SenderClientId)
            {
                result = BpfAuthorityExecutionResult.Reject("object_busy");
                return true;
            }

            ulong existingOwner;
            if (!HostAuthority.Claims.TryAcquire(key, request.SenderClientId, out existingOwner))
            {
                result = BpfAuthorityExecutionResult.Reject("object_busy");
                return true;
            }

            objectClaims[key] = request.SenderClientId;
            result = BpfAuthorityExecutionResult.Ok(true, request.SenderClientId.ToString());
            return true;
        }

        private bool ExecuteRelease(in BpfRequestEnvelope request, out BpfAuthorityExecutionResult result)
        {
            string key = request.ObjectId.ToString();
            ulong owner;
            if (!objectClaims.TryGetValue(key, out owner) || owner != request.SenderClientId)
            {
                result = BpfAuthorityExecutionResult.Reject("not_claim_owner");
                return true;
            }

            if (!HostAuthority.Claims.Release(key, request.SenderClientId))
            {
                result = BpfAuthorityExecutionResult.Reject("not_claim_owner");
                return true;
            }

            objectClaims.Remove(key);
            result = BpfAuthorityExecutionResult.Ok(true, string.Empty);
            return true;
        }

        private bool ExecuteModuleAction(in BpfRequestEnvelope request,
            out BpfAuthorityExecutionResult result, out string moduleKey, out string moduleState)
        {
            moduleKey = null;
            moduleState = null;
            string action = request.ActionKey ?? string.Empty;
            int separator = action.IndexOf('|');
            if (separator <= 0)
            {
                result = BpfAuthorityExecutionResult.Reject("missing_module_key");
                return true;
            }

            moduleKey = action.Substring(0, separator);
            string command = action.Substring(separator + 1);
            string key = request.NodeName + "|" + moduleKey;
            string existing;
            if (!HostModuleStates.TryGetValue(key, out existing))
            {
                existing = "{}";
            }

            Dictionary<string, string> state = BpfCollabJson.Parse(existing);
            Dictionary<string, string> data = BpfCollabJson.Parse(request.InputData);
            if (data.Count == 0)
            {
                data = BpfCollabJson.Parse(BpfCollabJson.Get(request.SpecialState, "data", string.Empty));
            }

            switch (moduleKey)
            {
                case "M02":
                    return HandleM02(request, command, state, out result, out moduleState);
                case "M05":
                    return HandleM05(request, command, state, data, out result, out moduleState);
                case "M06":
                case "M07":
                    return HandleRack(request, moduleKey, command, state, data, out result, out moduleState);
                case "M08":
                    return HandleM08(request, command, state, out result, out moduleState);
                case "M09":
                    return HandleM09(request, command, state, data, out result, out moduleState);
                case "M10":
                case "M11":
                    return HandleRackEntry(request, moduleKey, command, state, data, out result, out moduleState);
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_module");
                    return true;
            }
        }

        private bool HandleM02(in BpfRequestEnvelope request, string command,
            Dictionary<string, string> state, out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            if (!string.Equals(request.NodeName, BpfCollaborationScope.M02, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            switch (command)
            {
                case "SummonUsb":
                    state["usbSummoned"] = "1";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "IpForm":
                case "InputForm":
                    state["form"] = request.InputData ?? "{}";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "IpSubmit":
                case "InputSubmit":
                    bool valid = request.InputData != "invalid";
                    if (!valid)
                    {
                        state["validation"] = "validation_failed:invalid_ip";
                        state["lastError"] = "invalid_ip";
                    }
                    else
                    {
                        state["validation"] = string.Empty;
                        state["lastError"] = string.Empty;
                        state["completed"] = "1";
                        HostTopic.stepIndex++;
                        HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
                    }

                    moduleState = BpfCollabJson.Serialize(state);
                    result = new BpfAuthorityExecutionResult
                    {
                        Accepted = true,
                        StateChanged = true,
                        Reason = valid ? string.Empty : "validation_failed:invalid_ip",
                        AuthoritativeState = moduleState,
                    };
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_m02_command");
                    return true;
            }
        }

        private bool HandleM05(in BpfRequestEnvelope request, string command,
            Dictionary<string, string> state, Dictionary<string, string> data,
            out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            if (!string.Equals(request.NodeName, BpfCollaborationScope.M05, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            switch (command)
            {
                case "DrawBackpack":
                    state["drawBackpack"] = data.ContainsKey("key") ? data["key"] : "pen";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "QrBackpack":
                    state["qrSummoned"] = "1";
                    state["qrBackpack"] = data.ContainsKey("key") ? data["key"] : "qr";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "DrawSegment":
                    if (data.ContainsKey("valid") && data["valid"] == "0")
                    {
                        state["lastError"] = "incorrect_segment";
                        moduleState = BpfCollabJson.Serialize(state);
                        result = new BpfAuthorityExecutionResult
                        {
                            Accepted = true,
                            StateChanged = true,
                            Reason = "incorrect_segment",
                            AuthoritativeState = moduleState,
                        };
                        return true;
                    }

                    int count = BpfCollabJson.GetInt(state, "segments", 0) + 1;
                    state["segments"] = count.ToString();
                    state["lastError"] = string.Empty;
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "QrPaste":
                    if (BpfCollabJson.Get(state, "qrSummoned", "0") != "1")
                    {
                        result = BpfAuthorityExecutionResult.Reject("qr_not_summoned");
                        return true;
                    }

                    int pairs = BpfCollabJson.GetInt(state, "pairs", 0) + 1;
                    state["pairs"] = pairs.ToString();
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_m05_command");
                    return true;
            }
        }

        private bool HandleRack(in BpfRequestEnvelope request, string moduleKey, string command,
            Dictionary<string, string> state, Dictionary<string, string> data,
            out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            string expectedNode = moduleKey == "M07" ? BpfCollaborationScope.M07 : BpfCollaborationScope.M06;
            if (!string.Equals(request.NodeName, expectedNode, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            if (command.StartsWith("RackSpawn", StringComparison.Ordinal))
            {
                if (BpfCollabJson.Get(state, "spawned", "0") == "1")
                {
                    result = BpfAuthorityExecutionResult.Reject("already_spawned");
                    return true;
                }

                state["spawned"] = "1";
                state["stepIndex"] = BpfCollabJson.Get(data, "stepIndex", "0");
                moduleState = BpfCollabJson.Serialize(state);
                result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                return true;
            }

            if (command.StartsWith("RackPlacement", StringComparison.Ordinal))
            {
                if (BpfCollabJson.Get(state, "spawned", "0") != "1" ||
                    BpfCollabJson.GetInt(state, "stepIndex", 0) != BpfCollabJson.GetInt(data, "stepIndex", 0))
                {
                    result = BpfAuthorityExecutionResult.Reject("placement_step_mismatch");
                    return true;
                }

                state["placed"] = (BpfCollabJson.GetInt(state, "placed", 0) + 1).ToString();
                moduleState = BpfCollabJson.Serialize(state);
                result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                return true;
            }

            if (command == "ConfirmInstruction")
            {
                if (BpfCollabJson.Get(state, "placed", "0") == "0")
                {
                    result = BpfAuthorityExecutionResult.Reject("assembly_not_placed");
                    return true;
                }

                state["stepIndex"] = (BpfCollabJson.GetInt(state, "stepIndex", 0) + 1).ToString();
                moduleState = BpfCollabJson.Serialize(state);
                result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                return true;
            }

            result = BpfAuthorityExecutionResult.Reject("unknown_rack_command");
            return true;
        }

        private bool HandleM08(in BpfRequestEnvelope request, string command,
            Dictionary<string, string> state, out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            if (!string.Equals(request.NodeName, BpfCollaborationScope.M08, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            switch (command)
            {
                case "Summon":
                case "Summon08":
                    state["backpack"] = dataValue(request, "key", "screwdriver");
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "CompleteScrew":
                    int next = BpfCollabJson.GetInt(state, "nextScrew", 0);
                    int index = ReadIndex(request);
                    if (index != next)
                    {
                        result = BpfAuthorityExecutionResult.Reject("screw_out_of_order");
                        return true;
                    }

                    next++;
                    state["nextScrew"] = next.ToString();
                    state["screwDone"] = next.ToString();
                    if (next >= 4)
                    {
                        state["allScrewsDone"] = "1";
                        state["lidGateOpen"] = "1";
                    }

                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "OpenLid":
                    if (BpfCollabJson.Get(state, "allScrewsDone", "0") != "1")
                    {
                        result = BpfAuthorityExecutionResult.Reject("lid_gate_closed");
                        return true;
                    }

                    state["lidOpen"] = "1";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_m08_command");
                    return true;
            }
        }

        private bool HandleM09(in BpfRequestEnvelope request, string command,
            Dictionary<string, string> state, Dictionary<string, string> data,
            out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            if (!string.Equals(request.NodeName, BpfCollaborationScope.M09, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            switch (command)
            {
                case "RobotMove":
                    state["x"] = BpfCollabJson.Get(data, "x", "0");
                    state["y"] = BpfCollabJson.Get(data, "y", "0");
                    state["z"] = BpfCollabJson.Get(data, "z", "0");
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "Checkpoint":
                    int next = BpfCollabJson.GetInt(state, "checkpoint", 0);
                    int index = ReadIndex(request);
                    if (index != next)
                    {
                        result = BpfAuthorityExecutionResult.Reject("checkpoint_out_of_order");
                        return true;
                    }

                    next++;
                    state["checkpoint"] = next.ToString();
                    state["checkpoint-" + index] = "1";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_m09_command");
                    return true;
            }
        }

        private bool HandleRackEntry(in BpfRequestEnvelope request, string moduleKey, string command,
            Dictionary<string, string> state, Dictionary<string, string> data,
            out BpfAuthorityExecutionResult result, out string moduleState)
        {
            moduleState = null;
            string expectedNode = moduleKey == "M11" ? BpfCollaborationScope.M11 : BpfCollaborationScope.M10;
            if (!string.Equals(request.NodeName, expectedNode, StringComparison.Ordinal))
            {
                result = BpfAuthorityExecutionResult.Reject("module_context_mismatch");
                return true;
            }

            switch (command)
            {
                case "SummonRack":
                    if (BpfCollabJson.Get(state, "summoned", "0") == "1")
                    {
                        result = BpfAuthorityExecutionResult.Reject("rack_already_summoned");
                        return true;
                    }

                    state["summoned"] = "1";
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                case "RackPose":
                    if (BpfCollabJson.Get(state, "summoned", "0") != "1")
                    {
                        result = BpfAuthorityExecutionResult.Reject("rack_not_summoned");
                        return true;
                    }

                    state["x"] = BpfCollabJson.Get(data, "x", "0");
                    state["y"] = BpfCollabJson.Get(data, "y", "0");
                    state["z"] = BpfCollabJson.Get(data, "z", "0");
                    moduleState = BpfCollabJson.Serialize(state);
                    result = BpfAuthorityExecutionResult.Ok(true, moduleState);
                    return true;
                default:
                    result = BpfAuthorityExecutionResult.Reject("unknown_rack_entry_command");
                    return true;
            }
        }

        private bool ExecuteModuleComplete(in BpfRequestEnvelope request, out BpfAuthorityExecutionResult result)
        {
            if (string.Equals(request.NodeName, BpfCollaborationScope.M08, StringComparison.Ordinal))
            {
                string key = request.NodeName + "|M08";
                string stateJson;
                if (!HostModuleStates.TryGetValue(key, out stateJson) ||
                    BpfCollabJson.Get(BpfCollabJson.Parse(stateJson), "allScrewsDone", "0") != "1")
                {
                    result = BpfAuthorityExecutionResult.Reject("module_incomplete");
                    return true;
                }
            }

            HostTopic.isSubmit = true;
            HostTopic.stepIndex++;
            HostTopic.haveScore++;
            HostAuthority.SyncTopicSnapshot(ToSnapshot(HostTopic), false);
            result = BpfAuthorityExecutionResult.Ok(true, "completed");
            return true;
        }

        private static string dataValue(in BpfRequestEnvelope request, string key, string fallback)
        {
            Dictionary<string, string> data = BpfCollabJson.Parse(request.InputData);
            return BpfCollabJson.Get(data, key, fallback);
        }

        private static int ParseInt(string value, int fallback)
        {
            int parsed;
            return int.TryParse((value ?? string.Empty).Trim(), out parsed) ? parsed : fallback;
        }

        private static int ReadIndex(in BpfRequestEnvelope request)
        {
            int index = BpfCollabJson.GetInt(BpfCollabJson.Parse(request.InputData), "index", int.MinValue);
            if (index == int.MinValue)
            {
                index = BpfCollabJson.GetInt(BpfCollabJson.Parse(request.SpecialState), "index", int.MinValue);
            }

            if (index == int.MinValue)
            {
                index = ParseInt(request.InputData, -1);
            }

            return index;
        }

        private void Broadcast()
        {
            for (int i = 0; i < endpoints.Length; i++)
            {
                Endpoint endpoint = endpoints[i];
                endpoint.appliedVersion = HostAuthority.StateVersion;
                endpoint.topic = HostTopic;
                endpoint.modules.Clear();
                foreach (KeyValuePair<string, string> pair in HostModuleStates)
                {
                    endpoint.modules[pair.Key] = pair.Value;
                }
            }
        }

        private Endpoint EndpointFor(ulong clientId)
        {
            for (int i = 0; i < endpoints.Length; i++)
            {
                if (endpoints[i].clientId == clientId)
                {
                    return endpoints[i];
                }
            }

            throw new ArgumentException("unknown endpoint " + clientId);
        }

        private static BpfTopicSnapshot ToSnapshot(in TopicModel topic)
        {
            return new BpfTopicSnapshot
            {
                nodeName = topic.nodeName,
                topicName = topic.topicName,
                stepIndex = topic.stepIndex,
                haveScore = topic.haveScore,
                errorNum = topic.errorNum,
                isSubmit = topic.isSubmit,
                selection = topic.selection,
                formValues = topic.formValues,
                specialState = topic.specialState,
            };
        }

        private static string DefaultTopicFor(string nodeName)
        {
            switch (nodeName)
            {
                case BpfCollaborationScope.M02: return "ip";
                case BpfCollaborationScope.M05: return "划线";
                case BpfCollaborationScope.M06: return "货架安装";
                case BpfCollaborationScope.M07: return "播种墙安装";
                case BpfCollaborationScope.M08: return "充电桩安装";
                case BpfCollaborationScope.M09: return "机器人入场";
                case BpfCollaborationScope.M10: return "货架入场";
                case BpfCollaborationScope.M11: return "流程测试";
                default: return "topic";
            }
        }
    }

    /// <summary>使用回环模型验证 Host / Client A / Client B 对 M02 与 M05–M11 的共享流程收敛。</summary>
    [TestFixture]
    public sealed class BpfCollaborationModuleLoopbackTests
    {
        [Test]
        public void M02_MembersShareInputSync_ValidationError_UsbSummon_AndFlowAdvance()
        {
            LoopbackSession session = new LoopbackSession();

            // Client B 发起召唤 U 盘；Host 执行并广播；A/B/Host 收敛。
            BpfRequestOutcome summon = session.Submit(2, BpfOperationKind.ModuleAction, "M02|SummonUsb");
            Assert.IsTrue(summon.Accepted, summon.ToString());
            session.AssertConverged();

            // Client A 输入并提交错误 IP：校验错误同步给全员，但流程不推进。
            BpfRequestOutcome input = session.Submit(1, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "192.168.1"));
            Assert.IsTrue(input.Accepted, input.ToString());
            Assert.AreEqual("192.168.1", BpfCollabJson.Get(session.HostTopic.formValues, "field0", string.Empty));
            session.AssertConverged();

            int stepBeforeInvalid = session.HostTopic.stepIndex;
            BpfRequestOutcome invalid = session.Submit(1, BpfOperationKind.ModuleAction, "M02|InputSubmit",
                inputData: "invalid");
            Assert.IsTrue(invalid.Accepted, invalid.ToString());
            Assert.AreEqual("validation_failed:invalid_ip", invalid.Reason);
            Assert.AreEqual(stepBeforeInvalid, session.HostTopic.stepIndex);
            StringAssert.Contains("validation_failed:invalid_ip",
                session.HostModuleStates[BpfCollaborationScope.M02 + "|M02"]);
            session.AssertConverged();

            // Client B 重新输入正确值并提交，全员收敛到下一步。
            session.Submit(2, BpfOperationKind.TextInput, "InputForm",
                inputData: BpfCollabJson.FromPairs("field0", "192.168.1.20"));
            BpfRequestOutcome valid = session.Submit(2, BpfOperationKind.ModuleAction, "M02|InputSubmit",
                inputData: "valid");
            Assert.IsTrue(valid.Accepted, valid.ToString());
            Assert.AreEqual(string.Empty, valid.Reason);
            Assert.AreEqual(stepBeforeInvalid + 1, session.HostTopic.stepIndex);
            session.AssertConverged();

            // Host 本地按钮提交（ButtonSubmit）同样要求全部成员同步。
            BpfRequestOutcome hostSubmit = session.Submit(0, BpfOperationKind.ButtonSubmit, "Submit",
                inputData: "ok");
            Assert.IsTrue(hostSubmit.Accepted, hostSubmit.ToString());
            session.AssertConverged();

            // Client A 触发流程进入 M05；拒绝越界目标节点 03。
            BpfRequestOutcome outOfScope = session.Submit(1, BpfOperationKind.FlowNavigate, "SelectModule",
                special: BpfCollabJson.FromPairs("flow", "SelectModule",
                    "targetNode", BpfCollaborationScope.ExcludedM03, "targetTopic", "x"));
            Assert.IsFalse(outOfScope.Accepted);
            Assert.AreEqual("target_node_out_of_scope", outOfScope.Reason);

            session.EnterNode(1, BpfCollaborationScope.M05, "划线");
            session.AssertConverged();
        }

        [Test]
        public void M05_DrawAndQrActions_AreAuthoritative_AndInvalidSegmentBroadcastsError()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(1, BpfCollaborationScope.M05, "划线");

            BpfRequestOutcome backpack = session.Submit(2, BpfOperationKind.ModuleAction, "M05|DrawBackpack",
                inputData: BpfCollabJson.FromPairs("key", "laser"));
            Assert.IsTrue(backpack.Accepted, backpack.ToString());
            session.AssertConverged();

            BpfRequestOutcome segmentOk = session.Submit(1, BpfOperationKind.ModuleAction, "M05|DrawSegment",
                inputData: BpfCollabJson.FromPairs("valid", "1", "index", "0"));
            Assert.IsTrue(segmentOk.Accepted, segmentOk.ToString());
            Assert.AreEqual(1, BpfCollabJson.GetInt(
                session.HostModuleStates[BpfCollaborationScope.M05 + "|M05"], "segments", 0));
            session.AssertConverged();

            int versionBeforeError = session.HostAuthority.StateVersion;
            BpfRequestOutcome segmentBad = session.Submit(2, BpfOperationKind.ModuleAction, "M05|DrawSegment",
                inputData: BpfCollabJson.FromPairs("valid", "0"));
            Assert.IsTrue(segmentBad.Accepted, segmentBad.ToString());
            Assert.AreEqual("incorrect_segment", segmentBad.Reason);
            Assert.AreEqual(versionBeforeError + 1, session.HostAuthority.StateVersion);
            Assert.AreEqual("incorrect_segment", BpfCollabJson.Get(
                session.HostModuleStates[BpfCollaborationScope.M05 + "|M05"], "lastError", string.Empty));
            session.AssertConverged();

            // 未从背包召唤二维码时贴码被拒绝；召唤后 Client A/B 均可贴码。
            BpfRequestOutcome qrRejected = session.Submit(1, BpfOperationKind.ModuleAction, "M05|QrPaste",
                inputData: BpfCollabJson.FromPairs("pair", "0"));
            Assert.IsFalse(qrRejected.Accepted);
            Assert.AreEqual("qr_not_summoned", qrRejected.Reason);

            session.Submit(2, BpfOperationKind.ModuleAction, "M05|QrBackpack",
                inputData: BpfCollabJson.FromPairs("key", "qr"));
            BpfRequestOutcome qrPaste = session.Submit(1, BpfOperationKind.ModuleAction, "M05|QrPaste",
                inputData: BpfCollabJson.FromPairs("pair", "0"));
            Assert.IsTrue(qrPaste.Accepted, qrPaste.ToString());
            Assert.AreEqual(1, BpfCollabJson.GetInt(
                session.HostModuleStates[BpfCollaborationScope.M05 + "|M05"], "pairs", 0));
            session.AssertConverged();
        }

        [Test]
        public void M06AndM07_RackAssembly_StepAdvance_AndNodeIsolation()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(1, BpfCollaborationScope.M06, "货架安装");
            session.EnterNode(2, BpfCollaborationScope.M07, "播种墙安装");

            // M07 节点下不允许用 M06 的模块键操作。
            BpfRequestOutcome wrongModule = session.Submit(1, BpfOperationKind.ModuleAction, "M06|RackSpawn|a",
                inputData: BpfCollabJson.FromPairs("stepIndex", "0"));
            Assert.IsFalse(wrongModule.Accepted);
            Assert.AreEqual("module_context_mismatch", wrongModule.Reason);

            BpfRequestOutcome spawn = session.Submit(1, BpfOperationKind.ModuleAction, "M07|RackSpawn|a",
                inputData: BpfCollabJson.FromPairs("stepIndex", "0"),
                stepOverride: 0);
            Assert.IsTrue(spawn.Accepted, spawn.ToString());
            session.AssertConverged();

            BpfRequestOutcome duplicateSpawn = session.Submit(2, BpfOperationKind.ModuleAction, "M07|RackSpawn|a",
                inputData: BpfCollabJson.FromPairs("stepIndex", "0"),
                stepOverride: 0);
            Assert.IsFalse(duplicateSpawn.Accepted);
            Assert.AreEqual("already_spawned", duplicateSpawn.Reason);

            BpfRequestOutcome placement = session.Submit(2, BpfOperationKind.ModuleAction,
                "M07|RackPlacement", inputData: BpfCollabJson.FromPairs("stepIndex", "0"),
                stepOverride: 9);
            Assert.IsTrue(placement.Accepted, placement.ToString());
            // 装配子步骤 stepIndex 不按面板步骤校验，因此上一步故意传 9 仍被接受。

            BpfRequestOutcome confirm = session.Submit(1, BpfOperationKind.ModuleAction,
                "M07|ConfirmInstruction", inputData: "{}");
            Assert.IsTrue(confirm.Accepted, confirm.ToString());
            Assert.AreEqual("1", BpfCollabJson.Get(
                session.HostModuleStates[BpfCollaborationScope.M07 + "|M07"], "stepIndex", "0"));
            session.AssertConverged();

            // M06 使用独立模块状态空间与独立步骤校验。
            session.EnterNode(0, BpfCollaborationScope.M06, "货架安装");
            BpfRequestOutcome m06Spawn = session.Submit(0, BpfOperationKind.ModuleAction, "M06|RackSpawn|b",
                inputData: BpfCollabJson.FromPairs("stepIndex", "0"), stepOverride: 0);
            Assert.IsTrue(m06Spawn.Accepted, m06Spawn.ToString());
            session.AssertConverged();
        }

        [Test]
        public void M08_ScrewOrder_Backpack_LidGate_AndModuleCompleteIdempotency()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(1, BpfCollaborationScope.M08, "充电桩安装");

            BpfRequestOutcome outOfOrder = session.Submit(2, BpfOperationKind.ModuleAction, "M08|CompleteScrew",
                inputData: BpfCollabJson.FromPairs("index", "1"));
            Assert.IsFalse(outOfOrder.Accepted);
            Assert.AreEqual("screw_out_of_order", outOfOrder.Reason);

            BpfRequestOutcome lidBefore = session.Submit(1, BpfOperationKind.ModuleAction, "M08|OpenLid");
            Assert.IsFalse(lidBefore.Accepted);
            Assert.AreEqual("lid_gate_closed", lidBefore.Reason);

            BpfRequestOutcome summon = session.Submit(2, BpfOperationKind.ModuleAction, "M08|Summon08",
                inputData: BpfCollabJson.FromPairs("key", "electric_screwdriver"));
            Assert.IsTrue(summon.Accepted, summon.ToString());

            for (int step = 0; step < 4; step++)
            {
                ulong sender = (ulong)(step % 2 == 0 ? 1 : 2);
                BpfRequestOutcome done = session.Submit(sender, BpfOperationKind.ModuleAction,
                    "M08|CompleteScrew", inputData: BpfCollabJson.FromPairs("index", step.ToString()));
                Assert.IsTrue(done.Accepted, done.ToString());

                // 同一螺丝已被完成：另一成员再次提交同一序号必须被权威拒绝，不重复推进。
                ulong other = sender == 1 ? 2UL : 1UL;
                BpfRequestOutcome duplicateScrew = session.Submit(other, BpfOperationKind.ModuleAction,
                    "M08|CompleteScrew", inputData: BpfCollabJson.FromPairs("index", step.ToString()));
                Assert.IsFalse(duplicateScrew.Accepted);
                Assert.AreEqual("screw_out_of_order", duplicateScrew.Reason);
            }

            BpfRequestOutcome lidOpen = session.Submit(1, BpfOperationKind.ModuleAction, "M08|OpenLid");
            Assert.IsTrue(lidOpen.Accepted, lidOpen.ToString());
            // 合箱盖门禁完成后，模块完成请求由 Client 发起，Host 权威推进。
            BpfRequestOutcome complete = session.Submit(2, BpfOperationKind.ModuleComplete, "M08Complete",
                seqOverride: 50);
            Assert.IsTrue(complete.Accepted, complete.ToString());
            Assert.AreEqual(1, session.HostTopic.stepIndex);
            session.AssertConverged();

            // 重放同一 requestSeq：不重复推进步骤。
            BpfRequestOutcome duplicateComplete = session.Submit(2, BpfOperationKind.ModuleComplete,
                "M08Complete", seqOverride: 50, expectedVersionOverride: 0);
            Assert.IsTrue(duplicateComplete.IsDuplicate);
            Assert.AreEqual(1, session.HostTopic.stepIndex);
        }

        [Test]
        public void M09_Checkpoints_RobotPose_LateJoin_AndReconnectSnapshot()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(1, BpfCollaborationScope.M09, "机器人入场");

            // A 召唤/移动机器人；B 用相同状态版本并行移动也被接受。
            int v = session.HostAuthority.StateVersion;
            BpfRequestOutcome moveA = session.Submit(1, BpfOperationKind.ModuleAction, "M09|RobotMove",
                inputData: BpfCollabJson.FromPairs("x", "1.5", "y", "0", "z", "2"), expectedVersionOverride: v);
            Assert.IsTrue(moveA.Accepted, moveA.ToString());
            BpfRequestOutcome moveB = session.Submit(2, BpfOperationKind.ModuleAction, "M09|RobotMove",
                inputData: BpfCollabJson.FromPairs("x", "2.5", "y", "0", "z", "3"), expectedVersionOverride: v);
            Assert.IsTrue(moveB.Accepted, moveB.ToString());
            Assert.AreEqual("2.5", BpfCollabJson.Get(
                session.HostModuleStates[BpfCollaborationScope.M09 + "|M09"], "x", string.Empty));
            session.AssertConverged();

            // 检查点严格按序：跨端交替完成 0/1/2。
            BpfRequestOutcome skip = session.Submit(1, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "2"));
            Assert.IsFalse(skip.Accepted);
            Assert.AreEqual("checkpoint_out_of_order", skip.Reason);

            Assert.IsTrue(session.Submit(1, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "0")).Accepted);
            Assert.IsTrue(session.Submit(2, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "1")).Accepted);
            Assert.IsTrue(session.Submit(1, BpfOperationKind.ModuleAction, "M09|Checkpoint",
                inputData: BpfCollabJson.FromPairs("index", "2")).Accepted);
            Assert.AreEqual(3, BpfCollabJson.GetInt(
                session.HostModuleStates[BpfCollaborationScope.M09 + "|M09"], "checkpoint", 0));
            session.AssertConverged();

            // 模拟 Client B 断线重连：Host 清理其旧占用与去重窗口后，重发快照可恢复共享状态。
            session.Submit(2, BpfOperationKind.Grab, "Grab", new BpfObjectId("03SingleplayerScene", "tool-b"));
            session.HostAuthority.OnClientDisconnected(2);
            BpfRequestOutcome reconnectSeq = session.Submit(2, BpfOperationKind.ModuleAction, "M09|RobotMove",
                inputData: BpfCollabJson.FromPairs("x", "3", "y", "0", "z", "4"), seqOverride: 1,
                expectedVersionOverride: session.HostAuthority.StateVersion);
            Assert.IsTrue(reconnectSeq.Accepted, reconnectSeq.ToString());
            Assert.IsFalse(reconnectSeq.IsDuplicate);
            session.AssertConverged();
        }

        [Test]
        public void M10AndM11_RackEntryWorkflow_SummonPose_Completion_AndReusedBackpackKeys()
        {
            LoopbackSession session = new LoopbackSession();
            session.EnterNode(1, BpfCollaborationScope.M10, "货架入场");

            BpfRequestOutcome poseBefore = session.Submit(2, BpfOperationKind.ModuleAction, "M10|RackPose",
                inputData: BpfCollabJson.FromPairs("x", "1", "y", "0", "z", "1"));
            Assert.IsFalse(poseBefore.Accepted);
            Assert.AreEqual("rack_not_summoned", poseBefore.Reason);

            BpfRequestOutcome summon = session.Submit(2, BpfOperationKind.ModuleAction, "M10|SummonRack");
            Assert.IsTrue(summon.Accepted, summon.ToString());
            BpfRequestOutcome duplicateSummon = session.Submit(1, BpfOperationKind.ModuleAction, "M10|SummonRack");
            Assert.IsFalse(duplicateSummon.Accepted);
            Assert.AreEqual("rack_already_summoned", duplicateSummon.Reason);

            // A/B 在相同旧版本下持续拖动货架位姿，仍可并行被接受。
            int v = session.HostAuthority.StateVersion;
            BpfRequestOutcome poseA = session.Submit(1, BpfOperationKind.ModuleAction, "M10|RackPose",
                inputData: BpfCollabJson.FromPairs("x", "1.2", "y", "0", "z", "1.2"), expectedVersionOverride: v);
            Assert.IsTrue(poseA.Accepted, poseA.ToString());
            BpfRequestOutcome poseB = session.Submit(2, BpfOperationKind.ModuleAction, "M10|RackPose",
                inputData: BpfCollabJson.FromPairs("x", "1.8", "y", "0", "z", "1.8"), expectedVersionOverride: v);
            Assert.IsTrue(poseB.Accepted, poseB.ToString());
            Assert.AreEqual("1.8", BpfCollabJson.Get(
                session.HostModuleStates[BpfCollaborationScope.M10 + "|M10"], "x", string.Empty));
            session.AssertConverged();

            // 进入 M11（复用同一工作流与背包组件）：M10 模块键不可用，M11 独立工作流从召唤开始。
            session.EnterNode(1, BpfCollaborationScope.M11, "流程测试");
            BpfRequestOutcome staleModule = session.Submit(1, BpfOperationKind.ModuleAction, "M10|SummonRack");
            Assert.IsFalse(staleModule.Accepted);
            Assert.AreEqual("module_context_mismatch", staleModule.Reason);

            BpfRequestOutcome m11Summon = session.Submit(2, BpfOperationKind.ModuleAction, "M11|SummonRack");
            Assert.IsTrue(m11Summon.Accepted, m11Summon.ToString());
            BpfRequestOutcome m11Pose = session.Submit(1, BpfOperationKind.ModuleAction, "M11|RackPose",
                inputData: BpfCollabJson.FromPairs("x", "2.2", "y", "0", "z", "2.2"));
            Assert.IsTrue(m11Pose.Accepted, m11Pose.ToString());
            BpfRequestOutcome m11Complete = session.Submit(2, BpfOperationKind.ModuleComplete, "M11Workflow");
            Assert.IsTrue(m11Complete.Accepted, m11Complete.ToString());
            session.AssertConverged();
        }
    }
}
