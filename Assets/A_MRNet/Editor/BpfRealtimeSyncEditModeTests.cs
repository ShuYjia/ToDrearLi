using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Netcode;

namespace Bpf.Networking.Tests
{
    /// <summary>协议 v6 状态提交/确认/心跳/清单/预览载荷序列化往返。</summary>
    [TestFixture]
    public sealed class BpfRealtimeProtocolPayloadTests
    {
        private static T RoundTrip<T>(T value) where T : struct, INetworkSerializable
        {
            using (FastBufferWriter writer = new FastBufferWriter(2048, Allocator.Temp))
            {
                writer.WriteNetworkSerializable(value);
                byte[] bytes = writer.ToArray();
                FastBufferReader reader = new FastBufferReader(bytes, Allocator.Temp);
                reader.ReadNetworkSerializable(out T result);
                reader.Dispose();
                return result;
            }
        }

        [Test]
        public void StateCommit_RoundTrips()
        {
            BpfStateCommitPayload payload = new BpfStateCommitPayload
            {
                epoch = 7,
                stateVersion = 12,
                stateHash = 0x1234567890ABCDEFUL,
                isSnapshot = true,
                snapshotId = BpfCollabText.To64("snap-7"),
            };

            BpfStateCommitPayload copy = RoundTrip(payload);

            Assert.AreEqual(7, copy.epoch);
            Assert.AreEqual(12, copy.stateVersion);
            Assert.AreEqual(payload.stateHash, copy.stateHash);
            Assert.IsTrue(copy.isSnapshot);
            Assert.AreEqual("snap-7", copy.snapshotId.ToString());
        }

        [Test]
        public void StateAckAndHeartbeat_RoundTrip()
        {
            BpfStateAckPayload ack = new BpfStateAckPayload
            {
                clientId = 4,
                epoch = 7,
                appliedStateVersion = 12,
                stateHash = 99UL,
                snapshotReady = true,
                nodeName = BpfCollabText.To64(BpfCollaborationScope.M05),
                topicName = BpfCollabText.To64("划线"),
            };
            BpfStateAckPayload ackCopy = RoundTrip(ack);
            Assert.AreEqual(4UL, ackCopy.clientId);
            Assert.AreEqual(7, ackCopy.epoch);
            Assert.AreEqual(12, ackCopy.appliedStateVersion);
            Assert.AreEqual(99UL, ackCopy.stateHash);
            Assert.IsTrue(ackCopy.snapshotReady);
            Assert.AreEqual(BpfCollaborationScope.M05, ackCopy.nodeName.ToString());

            BpfSyncHeartbeatPayload beat = new BpfSyncHeartbeatPayload
            {
                epoch = 7,
                stateVersion = 13,
                stateHash = ulong.MaxValue - 3,
            };
            BpfSyncHeartbeatPayload beatCopy = RoundTrip(beat);
            Assert.AreEqual(7, beatCopy.epoch);
            Assert.AreEqual(13, beatCopy.stateVersion);
            Assert.AreEqual(beat.stateHash, beatCopy.stateHash);
        }

        [Test]
        public void SnapshotManifestAndRequest_RoundTrip()
        {
            BpfSnapshotManifestPayload manifest = new BpfSnapshotManifestPayload
            {
                epoch = 9,
                stateVersion = 21,
                stateHash = 555UL,
                snapshotId = BpfCollabText.To64("epoch-9-v21"),
                sectionMask = BpfSnapshotSections.All,
            };
            BpfSnapshotManifestPayload manifestCopy = RoundTrip(manifest);
            Assert.AreEqual(9, manifestCopy.epoch);
            Assert.AreEqual(21, manifestCopy.stateVersion);
            Assert.AreEqual(555UL, manifestCopy.stateHash);
            Assert.AreEqual("epoch-9-v21", manifestCopy.snapshotId.ToString());
            Assert.AreEqual(BpfSnapshotSections.All, manifestCopy.sectionMask);

            BpfSnapshotRequestPayload request = new BpfSnapshotRequestPayload
            {
                epoch = 9,
                appliedStateVersion = 21,
                stateHash = 555UL,
                isReconnect = true,
                reason = BpfSnapshotRequestReason.SceneReady,
            };
            BpfSnapshotRequestPayload requestCopy = RoundTrip(request);
            Assert.AreEqual(9, requestCopy.epoch);
            Assert.AreEqual(21, requestCopy.appliedStateVersion);
            Assert.IsTrue(requestCopy.isReconnect);
            Assert.AreEqual(BpfSnapshotRequestReason.SceneReady, requestCopy.reason);
        }

        [Test]
        public void ContinuousPreviewAndExtendedPose_RoundTrip()
        {
            BpfContinuousPreviewPayload preview = new BpfContinuousPreviewPayload
            {
                epoch = 3,
                seq = 17,
                channel = BpfCollabText.To64("M05.MoDou"),
                handleId = new BpfObjectId("03", "手柄"),
                active = true,
                stateJson = BpfCollabText.To512("{\"sx\":\"1\"}"),
            };
            BpfContinuousPreviewPayload previewCopy = RoundTrip(preview);
            Assert.AreEqual(3, previewCopy.epoch);
            Assert.AreEqual(17u, previewCopy.seq);
            Assert.AreEqual("M05.MoDou", previewCopy.channel.ToString());
            Assert.AreEqual(preview.handleId, previewCopy.handleId);
            Assert.IsTrue(previewCopy.active);
            Assert.AreEqual("{\"sx\":\"1\"}", previewCopy.stateJson.ToString());

            BpfInteractivePosePayload pose = new BpfInteractivePosePayload
            {
                id = new BpfObjectId("03", "机器人"),
                posX = 1.5f,
                ownerClientId = 2,
                held = true,
                epoch = 3,
                seq = 88,
                flags = BpfInteractivePoseFlags.Held | BpfInteractivePoseFlags.HostOrigin,
            };
            BpfInteractivePosePayload poseCopy = RoundTrip(pose);
            Assert.AreEqual(3, poseCopy.epoch);
            Assert.AreEqual(88u, poseCopy.seq);
            Assert.AreEqual((byte)(BpfInteractivePoseFlags.Held | BpfInteractivePoseFlags.HostOrigin),
                poseCopy.flags);
        }

        [Test]
        public void SnapshotSections_AreDistinctBits()
        {
            Assert.AreEqual(BpfSnapshotSections.Topic | BpfSnapshotSections.Modules |
                BpfSnapshotSections.Racks | BpfSnapshotSections.Objects |
                BpfSnapshotSections.Interactive, BpfSnapshotSections.All);
            Assert.IsTrue((BpfInteractivePoseFlags.Final & BpfInteractivePoseFlags.Locked) == 0);
            Assert.IsTrue((BpfInteractivePoseFlags.Locked & BpfInteractivePoseFlags.Held) == 0);
        }
    }

    /// <summary>确定性状态哈希与连续通道/确认跟踪/快照暂存的纯逻辑测试。</summary>
    [TestFixture]
    public sealed class BpfRealtimeSyncModelTests
    {
        private static BpfTopicSnapshot MakeTopic()
        {
            return new BpfTopicSnapshot
            {
                nodeName = BpfCollaborationScope.M05,
                topicName = "划线",
                stepIndex = 2,
                haveScore = 1,
                errorNum = 0,
                isSubmit = false,
                selection = "A|B",
                formValues = "{}",
                specialState = "{}",
            };
        }

        private static List<BpfModuleStateRecord> MakeModules()
        {
            return new List<BpfModuleStateRecord>
            {
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M05,
                    moduleKey = "M05",
                    stateJson = "{\"segments\":\"2\"}",
                    stateVersion = 4,
                },
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M02,
                    moduleKey = "M02",
                    stateJson = "{\"ipPage\":\"1\"}",
                    stateVersion = 3,
                },
            };
        }

        private static List<KeyValuePair<string, ulong>> MakeClaims()
        {
            return new List<KeyValuePair<string, ulong>>
            {
                new KeyValuePair<string, ulong>("b", 2UL),
                new KeyValuePair<string, ulong>("a", 1UL),
            };
        }

        private static List<BpfObjectState> MakeObjects(int value = 1)
        {
            return new List<BpfObjectState>
            {
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "grab-b"),
                    used = true,
                    ownerClientId = 2,
                    value = value,
                },
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "grab-a"),
                    used = true,
                    ownerClientId = 1,
                    value = 9,
                },
            };
        }

        private static ulong Hash(int version = 5, BpfTopicSnapshot? topic = null,
            IList<BpfModuleStateRecord> modules = null,
            IEnumerable<KeyValuePair<string, ulong>> claims = null,
            IList<BpfObjectState> objects = null)
        {
            return BpfSyncHash.Compute(version, topic ?? MakeTopic(),
                modules ?? MakeModules(), claims ?? MakeClaims(), objects ?? MakeObjects());
        }

        [Test]
        public void SyncHash_IsOrderIndependentAndStable()
        {
            ulong baseline = Hash();
            Assert.AreEqual(baseline, Hash());

            List<BpfModuleStateRecord> reversedModules = MakeModules();
            reversedModules.Reverse();
            List<KeyValuePair<string, ulong>> reversedClaims = MakeClaims();
            reversedClaims.Reverse();
            List<BpfObjectState> reversedObjects = MakeObjects();
            reversedObjects.Reverse();

            ulong reordered = BpfSyncHash.Compute(5, MakeTopic(), reversedModules,
                reversedClaims, reversedObjects);
            Assert.AreEqual(baseline, reordered);
        }

        [Test]
        public void SyncHash_IsSensitiveToDiscreteStateAndClaims()
        {
            ulong baseline = Hash();
            Assert.AreNotEqual(baseline, Hash(version: 6));

            BpfTopicSnapshot changedTopic = MakeTopic();
            changedTopic.stepIndex = 3;
            Assert.AreNotEqual(baseline, Hash(topic: changedTopic));

            List<BpfModuleStateRecord> changedModules = MakeModules();
            BpfModuleStateRecord record = changedModules[0];
            record.stateJson = "{\"segments\":\"3\"}";
            changedModules[0] = record;
            Assert.AreNotEqual(baseline, Hash(modules: changedModules));

            List<KeyValuePair<string, ulong>> changedClaims = MakeClaims();
            changedClaims[0] = new KeyValuePair<string, ulong>("b", 3UL);
            Assert.AreNotEqual(baseline, Hash(claims: changedClaims));

            List<BpfObjectState> changedObjects = MakeObjects();
            BpfObjectState state = changedObjects[0];
            state.ownerClientId = 9;
            changedObjects[0] = state;
            Assert.AreNotEqual(baseline, Hash(objects: changedObjects));
        }

        [Test]
        public void SyncHash_IgnoresUnusedObjectsAndOneShotValues()
        {
            ulong baseline = Hash();

            // 一次性点击 value 递增不参与哈希，避免仅计数不同造成两端哈希不一致。
            Assert.AreEqual(baseline, Hash(objects: MakeObjects(value: 99)));

            // 未 used 的对象不参与哈希。
            List<BpfObjectState> withUnused = MakeObjects();
            withUnused.Add(new BpfObjectState
            {
                id = new BpfObjectId("03", "unused"),
                used = false,
                ownerClientId = 7,
                value = 5,
            });
            Assert.AreEqual(baseline, Hash(objects: withUnused));
        }

        [Test]
        public void SyncHash_ContinuousPreviewDoesNotAffectDiscreteHash()
        {
            // 预览载荷不在哈希输入中：离散状态不变时哈希恒定。
            ulong before = Hash();
            BpfContinuousPreviewPayload preview = new BpfContinuousPreviewPayload
            {
                epoch = 2,
                seq = 1,
                channel = BpfCollabText.To64("M05.MoDou"),
                active = true,
                stateJson = BpfCollabText.To512("{\"sx\":\"9\",\"sz\":\"8\"}"),
            };
            Assert.IsTrue(preview.active);
            Assert.AreEqual(before, Hash());
        }

        // ------------------------------------------------------------ 连续通道

        [Test]
        public void ContinuousChannel_SequencesAreIndependentPerObject()
        {
            BpfContinuousChannelTable table = new BpfContinuousChannelTable();
            bool hardA;
            bool hardB;
            Assert.IsTrue(table.TryAcceptRemotePose("a", 1, 1, false, false, out hardA));
            Assert.IsTrue(table.TryAcceptRemotePose("b", 1, 1, false, false, out hardB));

            // a 收到旧序号被丢弃，b 正常推进。
            bool ignored;
            Assert.IsFalse(table.TryAcceptRemotePose("a", 1, 1, false, false, out ignored));
            Assert.IsTrue(table.TryAcceptRemotePose("b", 1, 2, false, false, out ignored));
        }

        [Test]
        public void ContinuousChannel_HostAcceptsOnlyClaimOwnerAndIncreasesSequence()
        {
            BpfContinuousChannelTable table = new BpfContinuousChannelTable();
            uint seq;
            Assert.IsFalse(table.TryAcceptOwnerCandidate("obj", 5, 1, 10, 1, 0.1f, out seq),
                "非当前占用人应拒绝");
            Assert.IsTrue(table.TryAcceptOwnerCandidate("obj", 1, 1, 1, 5, 0.1f, out seq));
            Assert.Greater(seq, 0u);

            uint staleSeq;
            Assert.IsFalse(table.TryAcceptOwnerCandidate("obj", 1, 1, 1, 5, 0.2f, out staleSeq),
                "重复 ownerSeq 应拒绝");

            uint nextSeq;
            Assert.IsTrue(table.TryAcceptOwnerCandidate("obj", 1, 1, 2, 5, 0.3f, out nextSeq));
            Assert.Greater(nextSeq, seq);
        }

        [Test]
        public void ContinuousChannel_FinalHardAlignsAndLockRejectsOldPoses()
        {
            BpfContinuousChannelTable table = new BpfContinuousChannelTable();
            bool hardAlign;
            Assert.IsTrue(table.TryAcceptRemotePose("obj", 2, 1, false, false, out hardAlign));
            Assert.IsFalse(hardAlign);

            Assert.IsTrue(table.TryAcceptRemotePose("obj", 2, 2, true, false, out hardAlign));
            Assert.IsTrue(hardAlign, "Final 必须硬对齐");

            uint lockedSeq = table.MarkLocked("obj", 2);
            Assert.IsTrue(table.IsLocked("obj"));
            Assert.Greater(lockedSeq, 2u);

            Assert.IsTrue(table.TryAcceptRemotePose("obj", 2, lockedSeq, true, true, out hardAlign));
            Assert.IsTrue(hardAlign);
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 2, lockedSeq + 1, false, false, out hardAlign),
                "锁定后普通位姿应拒绝");
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 2, lockedSeq + 2, true, false, out hardAlign),
                "锁定后旧序号最终帧也应拒绝");
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 2, lockedSeq - 1, false, false, out hardAlign));
        }

        [Test]
        public void ContinuousChannel_OwnerTimesOutAndOldEpochIsRejected()
        {
            BpfContinuousChannelTable table = new BpfContinuousChannelTable();
            table.TrackClaimOwner("obj", 3, 8, 1f);
            ulong expired;
            Assert.IsFalse(table.TryExpireOwner("obj", 1.5f, 1f, out expired));
            Assert.IsTrue(table.TryExpireOwner("obj", 2.5f, 1f, out expired));
            Assert.AreEqual(8UL, expired);

            bool ignored;
            Assert.IsTrue(table.TryAcceptRemotePose("obj", 3, 1, false, false, out ignored));
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 2, 5, false, false, out ignored),
                "旧会话 epoch 包应丢弃");
            Assert.IsTrue(table.TryAcceptRemotePose("obj", 4, 1, false, false, out ignored),
                "新会话 epoch 接受");
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 3, 99, false, false, out ignored),
                "切到新 epoch 后旧 epoch 仍丢弃");
        }

        [Test]
        public void ContinuousChannel_SnapshotSeedPreventsOldPoseRollback()
        {
            BpfContinuousChannelTable table = new BpfContinuousChannelTable();
            table.SeedFromSnapshot("obj", 5, 30, true);
            bool hardAlign;
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 5, 29, false, false, out hardAlign));
            Assert.IsFalse(table.TryAcceptRemotePose("obj", 5, 31, false, false, out hardAlign));
            Assert.IsTrue(table.IsLocked("obj"));
        }

        // ------------------------------------------------------------ Host 跟踪

        [Test]
        public void HostTracker_MatchingAckClearsPendingWithoutDirectives()
        {
            BpfHostSyncTracker tracker = new BpfHostSyncTracker();
            tracker.OnConnected(2, 0f);
            tracker.TrackCommit(2, 4, 77UL, 0f);
            BpfHostAckResult result = tracker.OnAck(2, 1, 4, 77UL, false, 1, 4, 77UL, 0.1f);
            Assert.AreEqual(BpfHostAckResult.Ok, result);

            List<BpfHostSyncDirective> directives = new List<BpfHostSyncDirective>();
            tracker.Tick(0.5f, 1f, 2, 0f, directives);
            Assert.AreEqual(0, directives.Count);
        }

        [Test]
        public void HostTracker_LaggingAckRetriesThenRequestsSnapshot()
        {
            BpfHostSyncTracker tracker = new BpfHostSyncTracker();
            tracker.OnConnected(2, 0f);
            tracker.TrackCommit(2, 4, 77UL, 0f);
            Assert.AreEqual(BpfHostAckResult.LaggingVersion,
                tracker.OnAck(2, 1, 3, 50UL, false, 1, 4, 77UL, 0.1f));

            List<BpfHostSyncDirective> directives = new List<BpfHostSyncDirective>();
            tracker.Tick(0.5f, 1f, 2, 0f, directives);
            Assert.AreEqual(1, directives.Count);
            Assert.AreEqual(BpfHostSyncDirectiveKind.RetryTargeted, directives[0].kind);
            Assert.AreEqual(2UL, directives[0].clientId);

            directives.Clear();
            tracker.Tick(0.8f, 1f, 2, 0f, directives);
            Assert.AreEqual(1, directives.Count);
            Assert.AreEqual(BpfHostSyncDirectiveKind.RetryTargeted, directives[0].kind);

            directives.Clear();
            tracker.Tick(1.1f, 1f, 2, 0f, directives);
            Assert.AreEqual(1, directives.Count);
            Assert.AreEqual(BpfHostSyncDirectiveKind.SendSnapshot, directives[0].kind);
            Assert.AreEqual(BpfSnapshotRequestReason.SnapshotTimeout, directives[0].reason);
        }

        [Test]
        public void HostTracker_HashMismatchKeepsPendingAndSnapshotTimeoutResends()
        {
            BpfHostSyncTracker tracker = new BpfHostSyncTracker();
            tracker.OnConnected(2, 0f);
            tracker.TrackCommit(2, 4, 77UL, 0f);
            Assert.AreEqual(BpfHostAckResult.HashMismatch,
                tracker.OnAck(2, 1, 4, 88UL, false, 1, 4, 77UL, 0.1f));
            Assert.AreEqual(0, tracker.PendingRetryCount(2));

            tracker.TrackSnapshot(2, 5, 0f);
            Assert.IsTrue(tracker.IsSnapshotInFlight(2));
            List<BpfHostSyncDirective> directives = new List<BpfHostSyncDirective>();
            tracker.Tick(1.5f, 1f, 2, 0f, directives);
            Assert.AreEqual(1, directives.Count);
            Assert.AreEqual(BpfHostSyncDirectiveKind.SendSnapshot, directives[0].kind);
            Assert.AreEqual(BpfSnapshotRequestReason.SnapshotTimeout, directives[0].reason);
        }

        // ------------------------------------------------------------ 快照暂存

        [Test]
        public void SnapshotBuffer_TracksPartsDeduplicatesAndRejectsMismatch()
        {
            BpfClientSnapshotBuffer buffer = new BpfClientSnapshotBuffer();
            int mask = BpfSnapshotSections.Topic | BpfSnapshotSections.Modules;
            Assert.IsTrue(buffer.Begin("snap-1", 3, 8, 123UL, mask));
            Assert.IsTrue(buffer.IsStaging);
            Assert.IsTrue(buffer.Matches("snap-1", 3, 8));
            Assert.IsFalse(buffer.Matches("snap-2", 3, 8));
            Assert.IsFalse(buffer.Matches("snap-1", 2, 8));

            bool complete;
            Assert.IsFalse(buffer.AcceptSectionPart(BpfSnapshotSections.Racks, 0, 1, out complete),
                "清单未声明的段应拒绝");
            Assert.IsTrue(buffer.AcceptSectionPart(BpfSnapshotSections.Topic, 0, 1, out complete));
            Assert.IsTrue(complete);
            Assert.IsTrue(buffer.AcceptSectionPart(BpfSnapshotSections.Topic, 0, 1, out complete));
            Assert.IsTrue(complete);
            Assert.IsFalse(buffer.HasAllSections, "模块段未到齐前不得视为完整");

            Assert.IsTrue(buffer.AcceptSectionPart(BpfSnapshotSections.Modules, 1, 2, out complete));
            Assert.IsFalse(complete);
            Assert.IsTrue(buffer.AcceptSectionPart(BpfSnapshotSections.Modules, 0, 2, out complete));
            Assert.IsTrue(complete);
            Assert.IsFalse(buffer.AcceptSectionPart(BpfSnapshotSections.Modules, 2, 3, out complete),
                "重复分片与不同 partCount 冲突应拒绝");
            Assert.IsTrue(buffer.HasAllSections);
            Assert.AreEqual(mask, buffer.ReceivedMask);

            buffer.Cancel();
            Assert.IsFalse(buffer.IsStaging);
            Assert.IsFalse(buffer.Matches("snap-1", 3, 8));
        }
    }
}
