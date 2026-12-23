using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using Unity.Collections;
using Unity.Netcode;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace Bpf.Networking.Tests
{
    /// <summary>
    /// 回归测试：快照规范化哈希、M02 安装/空状态容错、缺失交互物容错与 AV 请求载荷。
    /// </summary>
    [TestFixture]
    public sealed class BpfSnapshotRecoveryTests
    {
        private const string ScenePath03 = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";

        private static BpfTopicSnapshot MakeTopic()
        {
            return new BpfTopicSnapshot
            {
                nodeName = BpfCollaborationScope.M05,
                topicName = "划线",
                stepIndex = 1,
                haveScore = 0,
                errorNum = 0,
                isSubmit = false,
                selection = string.Empty,
                formValues = "{}",
                specialState = "{}",
            };
        }

        [Test]
        public void CollabJson_NormalizeState_UnifiesEmptyAndEmptyObject()
        {
            Assert.AreEqual("{}", BpfCollabJson.NormalizeState(null));
            Assert.AreEqual("{}", BpfCollabJson.NormalizeState(string.Empty));
            Assert.AreEqual("{}", BpfCollabJson.NormalizeState("   "));
            Assert.AreEqual("{}", BpfCollabJson.NormalizeState(" {} "));
            Assert.AreEqual("{\"a\":\"1\"}", BpfCollabJson.NormalizeState("{\"a\":\"1\"}"));
        }

        [Test]
        public void NormalizedHash_EmptyAndBracesModuleStatesMatch()
        {
            List<BpfModuleStateRecord> empty = new List<BpfModuleStateRecord>
            {
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M02,
                    moduleKey = "M02",
                    stateJson = string.Empty,
                },
            };
            List<BpfModuleStateRecord> braces = new List<BpfModuleStateRecord>
            {
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M02,
                    moduleKey = "M02",
                    stateJson = "{}",
                },
            };
            List<BpfObjectState> objects = new List<BpfObjectState>
            {
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "grab-a"),
                    used = true,
                    ownerClientId = 2,
                },
            };

            ulong host = BpfSyncHash.ComputeNormalized(7, MakeTopic(), empty, objects);
            ulong client = BpfSyncHash.ComputeNormalized(7, MakeTopic(), braces, objects);
            Assert.AreEqual(host, client, "空串与 {} 规范化后两端哈希必须一致");
        }

        [Test]
        public void NormalizedHash_MergedInteractiveClaimsMatchHostObjects()
        {
            BpfObjectId grabbed = new BpfObjectId("03", "grab-b");
            List<BpfObjectState> hostObjects = new List<BpfObjectState>
            {
                new BpfObjectState
                {
                    id = grabbed,
                    used = true,
                    ownerClientId = 2,
                    value = 5,
                },
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "grab-a"),
                    used = true,
                    ownerClientId = 1,
                    value = 9,
                },
            };

            // Client 合并 objects + interactive 后产生同一形态（顺序打乱、含未占用项）。
            List<BpfObjectState> clientMerged = new List<BpfObjectState>
            {
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "unused"),
                    used = false,
                    ownerClientId = 9,
                    value = 3,
                },
                new BpfObjectState
                {
                    id = new BpfObjectId("03", "grab-a"),
                    used = true,
                    ownerClientId = 1,
                    value = 0,
                },
                new BpfObjectState
                {
                    id = grabbed,
                    used = true,
                    ownerClientId = 2,
                    value = 99,
                },
            };

            List<BpfModuleStateRecord> modules = new List<BpfModuleStateRecord>
            {
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M02,
                    moduleKey = "M02",
                    stateJson = "{\"usbSummoned\":\"False\"}",
                },
                new BpfModuleStateRecord
                {
                    nodeName = BpfCollaborationScope.M05,
                    moduleKey = "M05",
                    stateJson = "{\"phase\":\"2\"}",
                },
            };
            List<BpfModuleStateRecord> reversed = new List<BpfModuleStateRecord>(modules);
            reversed.Reverse();

            ulong host = BpfSyncHash.ComputeNormalized(3, MakeTopic(), modules, hostObjects);
            ulong client = BpfSyncHash.ComputeNormalized(3, MakeTopic(), reversed, clientMerged);
            Assert.AreEqual(host, client, "占用合并与顺序/一次性 value 不应造成哈希分歧");

            List<BpfObjectState> changedOwner = new List<BpfObjectState>(hostObjects);
            BpfObjectState changed = changedOwner[0];
            changed.ownerClientId = 8;
            changedOwner[0] = changed;
            Assert.AreNotEqual(host,
                BpfSyncHash.ComputeNormalized(3, MakeTopic(), modules, changedOwner));
        }

        [Test]
        public void M02Adapter_WithoutBootstrap_CapturesEmptyAndIgnoresInactiveModuleState()
        {
            GameObject go = new GameObject("M02Adapter_Test");
            try
            {
                BpfM02CollaborationSync adapter = go.AddComponent<BpfM02CollaborationSync>();
                Assert.AreEqual(string.Empty, adapter.CaptureState(),
                    "bootstrap 未安装时不得伪造非空 M02 状态拖垮整份快照");
                Assert.IsTrue(adapter.ApplyRemoteState(string.Empty, 1));
                Assert.IsTrue(adapter.ApplyRemoteState("{\"usbSummoned\":\"False\"}", 2),
                    "非活动节点缺少 M02 bootstrap 时应忽略该模块状态");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void M02Installer_AttachesBootstrapToStepObjsIn03Scene()
        {
            MethodInfo register = typeof(TexCore_M02ServerInstallBootstrap).GetMethod(
                "RegisterSceneLoadHandler", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(register, "缺少 BeforeSceneLoad 场景加载注册入口");
            RuntimeInitializeOnLoadMethodAttribute attribute =
                register.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>();
            Assert.IsNotNull(attribute);
            Assert.AreEqual(RuntimeInitializeLoadType.BeforeSceneLoad, attribute.loadType);

            MethodInfo install = typeof(TexCore_M02ServerInstallBootstrap).GetMethod(
                "InstallIntoScene", BindingFlags.Static | BindingFlags.NonPublic, null,
                new[] { typeof(Scene) }, null);
            Assert.IsNotNull(install, "缺少按场景安装的重载");

            WithScene03(scene =>
            {
                TexCore_StepObj steps = FindSceneComponent<TexCore_StepObj>(scene, "StepObjs");
                Assert.IsNotNull(steps, "03 场景缺少 StepObjs");
                TexCore_M02ServerInstallBootstrap existing =
                    steps.GetComponent<TexCore_M02ServerInstallBootstrap>();
                bool added = existing == null;
                try
                {
                    if (added)
                    {
                        install.Invoke(null, new object[] { scene });
                    }

                    Assert.IsNotNull(steps.GetComponent<TexCore_M02ServerInstallBootstrap>(),
                        "03 场景加载后应自动挂载 M02 bootstrap");
                }
                finally
                {
                    TexCore_M02ServerInstallBootstrap created =
                        steps.GetComponent<TexCore_M02ServerInstallBootstrap>();
                    if (added && created != null)
                    {
                        UnityEngine.Object.DestroyImmediate(created);
                    }
                }
            });
        }

        [Test]
        public void InteractiveSnapshot_MissingIdIsTolerated()
        {
            List<BpfInteractiveSnapshotItem> items = new List<BpfInteractiveSnapshotItem>
            {
                new BpfInteractiveSnapshotItem
                {
                    id = new BpfObjectId("03", "missing-for-snapshot-test"),
                    posX = 1f,
                    rotW = 1f,
                    held = false,
                },
            };

            Assert.IsTrue(BpfInteractiveRegistry.ApplySnapshotItems(items),
                "缺失单个交互对象不应导致整份快照失败");
        }

        [Test]
        public void AvActionRequestPayload_RoundTrips()
        {
            BpfAvActionRequestPayload payload = new BpfAvActionRequestPayload
            {
                clientId = 3,
                kind = 4,
                state = 0,
                argument = 0.5,
                assetName = BpfCollabText.To64("video_a"),
            };

            using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp))
            {
                writer.WriteNetworkSerializable(payload);
                byte[] bytes = writer.ToArray();
                FastBufferReader reader = new FastBufferReader(bytes, Allocator.Temp);
                reader.ReadNetworkSerializable(out BpfAvActionRequestPayload copy);
                reader.Dispose();
                Assert.AreEqual(3UL, copy.clientId);
                Assert.AreEqual((byte)4, copy.kind);
                Assert.AreEqual((byte)0, copy.state);
                Assert.AreEqual(0.5, copy.argument);
                Assert.AreEqual("video_a", copy.assetName.ToString());
            }
        }

        [Test]
        public void AvActionForward_SinglePlayerDoesNotForward()
        {
            Assert.IsFalse(BpfSessionAVSync.TryForwardClientAction("video", "demo", 0),
                "单机/未建房时不得走 Client→Host 转发");
            Assert.IsFalse(BpfSessionAVSync.TryForwardClientAction("unknown", "demo", 0));
        }

        private static void WithScene03(Action<Scene> verify)
        {
            Scene scene = SceneManager.GetSceneByPath(ScenePath03);
            bool closeAfterTest = !scene.IsValid() || !scene.isLoaded;
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                if (closeAfterTest)
                {
                    scene = EditorSceneManager.OpenScene(ScenePath03, OpenSceneMode.Additive);
                }

                verify(scene);
            }
            finally
            {
                if (closeAfterTest && scene.IsValid() && scene.isLoaded)
                {
                    EditorSceneManager.CloseScene(scene, true);
                }

                LogAssert.ignoreFailingMessages = previousIgnore;
            }
        }

        private static T FindSceneComponent<T>(Scene scene, string objectName) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (T component in root.GetComponentsInChildren<T>(true))
                {
                    if (component != null &&
                        string.Equals(component.gameObject.name, objectName, StringComparison.Ordinal))
                    {
                        return component;
                    }
                }
            }

            return null;
        }
    }
}
