using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

/// <summary>
/// 步骤物体显隐三态规则、运行时重新绑定刷新与主线/测试副本步骤树回归。
/// </summary>
public sealed class TexCore_StepStateTests
{
    private readonly List<GameObject> created = new List<GameObject>();

    [TearDown]
    public void TearDown()
    {
        for (int i = created.Count - 1; i >= 0; i--)
        {
            if (created[i] != null)
            {
                Object.DestroyImmediate(created[i]);
            }
        }

        created.Clear();
    }

    private GameObject NewObject(string name)
    {
        GameObject go = new GameObject(name);
        created.Add(go);
        return go;
    }

    private TexCore_StepObjectState NewReporter(string name, out GameObject reporter)
    {
        reporter = NewObject(name);
        return reporter.AddComponent<TexCore_StepObjectState>();
    }

    private NodeObjs BuildTree(TexCore_StepObj tree, params TexCore_StepObjectState[] reporters)
    {
        GameObject nodePrefab = NewObject("TestNodePrefab");
        GameObject topicPrefab = NewObject("TestTopicPrefab");
        TopicObjs topic = new TopicObjs
        {
            topicPrefab = topicPrefab,
            topicObjs = new List<StepObjs>(),
        };
        for (int i = 0; i < reporters.Length; i++)
        {
            if (reporters[i] == null)
            {
                continue;
            }

            topic.topicObjs.Add(new StepObjs
            {
                stepIndex = i,
                stepObjs = new List<GameObject> { reporters[i].gameObject },
            });
        }

        NodeObjs node = new NodeObjs
        {
            nodePrefab = nodePrefab,
            nodeObjs = new List<TopicObjs> { topic },
        };
        tree.interacterObjs = new List<NodeObjs> { node };
        return node;
    }

    [Test]
    public void MessageState_StepZero_MarksCurrentWaitingAndFutureUnfinished()
    {
        TexCore_StepObj tree = NewObject("StepTree").AddComponent<TexCore_StepObj>();
        GameObject currentGo;
        GameObject futureGo;
        TexCore_StepObjectState current = NewReporter("Current", out currentGo);
        TexCore_StepObjectState future = NewReporter("Future", out futureGo);

        GameObject currentExclusive = NewObject("CurrentExclusive");
        currentExclusive.SetActive(false);
        GameObject futureExclusive = NewObject("FutureExclusive");
        current.Configure(new[] { currentExclusive }, null, null, null, null, null);
        future.Configure(null, null, null, null, null, new[] { futureExclusive });
        BuildTree(tree, current, future);

        tree.MessageState(0, 0, 0);

        Assert.AreEqual(FinishState.等待触发, current.state, "当前步骤应为等待触发");
        Assert.AreEqual(FinishState.未完成, future.state, "之后步骤应为未完成");
        Assert.IsTrue(currentExclusive.activeSelf, "当前步骤专属物体应显示");
        Assert.IsFalse(futureExclusive.activeSelf, "之后步骤专属物体必须隐藏");
    }

    [Test]
    public void MessageState_MapsPriorCompleted_CurrentWaiting_FutureUnfinished()
    {
        TexCore_StepObj tree = NewObject("StepTree").AddComponent<TexCore_StepObj>();
        GameObject priorGo;
        GameObject currentGo;
        GameObject futureGo;
        TexCore_StepObjectState prior = NewReporter("Prior", out priorGo);
        TexCore_StepObjectState current = NewReporter("Current", out currentGo);
        TexCore_StepObjectState future = NewReporter("Future", out futureGo);

        GameObject priorExclusive = NewObject("PriorExclusive");
        priorExclusive.SetActive(false);
        GameObject currentExclusive = NewObject("CurrentExclusive");
        currentExclusive.SetActive(false);
        GameObject futureExclusive = NewObject("FutureExclusive");

        prior.Configure(null, null, new[] { priorExclusive }, null, null, null);
        current.Configure(new[] { currentExclusive }, null, null, null, null, null);
        future.Configure(null, null, null, null, null, new[] { futureExclusive });
        BuildTree(tree, prior, current, future);

        tree.MessageState(0, 0, 1);

        Assert.AreEqual(FinishState.已完成, prior.state, "之前步骤应为已完成");
        Assert.AreEqual(FinishState.等待触发, current.state, "当前步骤应为等待触发");
        Assert.AreEqual(FinishState.未完成, future.state, "之后步骤应为未完成");
        Assert.IsTrue(priorExclusive.activeSelf, "已完成步骤按显隐配置显示");
        Assert.IsTrue(currentExclusive.activeSelf, "当前步骤专属物体应显示");
        Assert.IsFalse(futureExclusive.activeSelf, "之后步骤专属物体必须隐藏");
    }

    [Test]
    public void ReapplyCurrentState_HidesNewlyBoundFutureStepObject()
    {
        TexCore_StepObj tree = NewObject("StepTree").AddComponent<TexCore_StepObj>();
        GameObject currentGo;
        TexCore_StepObjectState current = NewReporter("Current", out currentGo);
        GameObject currentExclusive = NewObject("CurrentExclusive");
        currentExclusive.SetActive(false);
        current.Configure(new[] { currentExclusive }, null, null, null, null, null);
        NodeObjs node = BuildTree(tree, current);

        tree.MessageState(0, 0, 0);
        Assert.IsTrue(currentExclusive.activeSelf);
        Assert.AreEqual(FinishState.等待触发, current.state);

        // 模拟 M02/M05 在应用过状态之后才运行时绑定未来步骤对象。
        GameObject futureGo;
        TexCore_StepObjectState future = NewReporter("FutureRuntimeBound", out futureGo);
        GameObject futureExclusive = NewObject("FutureRuntimeExclusive");
        future.Configure(null, null, null, null, null, new[] { futureExclusive });
        Assert.IsTrue(futureExclusive.activeSelf, "绑定前保持 Prefab 默认激活");
        node.nodeObjs[0].topicObjs.Add(new StepObjs
        {
            stepIndex = 1,
            stepObjs = new List<GameObject> { futureGo },
        });

        Assert.IsTrue(tree.ReapplyCurrentState(), "应按最近上下文重新应用");
        Assert.AreEqual(FinishState.未完成, future.state, "新绑定的未来步骤应为未完成");
        Assert.IsFalse(futureExclusive.activeSelf, "新绑定的未来对象不能因默认激活而提前显示");
        Assert.AreEqual(FinishState.等待触发, current.state);
        Assert.IsTrue(currentExclusive.activeSelf);
    }

    [Test]
    public void ReapplyCurrentState_BeforeAnyContext_ReturnsFalse()
    {
        TexCore_StepObj tree = NewObject("StepTree").AddComponent<TexCore_StepObj>();
        GameObject reporterGo;
        TexCore_StepObjectState reporter = NewReporter("Reporter", out reporterGo);
        BuildTree(tree, reporter);

        Assert.IsFalse(tree.HasLastStateContext);
        Assert.IsFalse(tree.ReapplyCurrentState());
    }

    [TestCase("Assets/A_MRNet/Sence/03SingleplayerScene.unity")]
    [TestCase("Assets/A_MRNet/Sence/0809.unity")]
    [TestCase("Assets/A_MRNet/Sence/0607.unity")]
    [TestCase("Assets/A_MRNet/Sence/09.unity")]
    public void AuditedScene_StepTreeEnterTopicAndVisibilityAreConsistent(string path)
    {
        Scene scene = SceneManager.GetSceneByPath(path);
        bool openedHere = !scene.IsValid() || !scene.isLoaded;
        if (openedHere)
        {
            // 场景加载会触发既有 RopeMesh 基线 Error 日志（StartPoint/EndPoint），
            // 本测试只关心步骤树断言，不将该历史日志计为失败。
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
            }
        }

        try
        {
            TexCore_StepObj tree = Resources.FindObjectsOfTypeAll<TexCore_StepObj>()
                .FirstOrDefault(t => t != null && t.gameObject.scene == scene);
            Assert.IsNotNull(tree, path + " 缺少 TexCore_StepObj");
            Assert.IsNotNull(tree.interacterObjs, path + " interacterObjs 为空");
            Assert.Greater(tree.interacterObjs.Count, 0, path + " 没有节点");

            var seenComponents = new HashSet<TexCore_InteracterBase>();
            int topicCount = 0;
            int stepCount = 0;
            for (int i = 0; i < tree.interacterObjs.Count; i++)
            {
                NodeObjs node = tree.interacterObjs[i];
                Assert.IsNotNull(node, path + " 节点 " + i + " 为空");
                Assert.IsNotNull(node.nodeObjs, path + " 节点 " + i + " 题目列表为空");
                for (int j = 0; j < node.nodeObjs.Count; j++)
                {
                    TopicObjs topic = node.nodeObjs[j];
                    Assert.IsNotNull(topic, path + " 节点 " + i + " 题目 " + j + " 为空");
                    if (topic.topicObjs == null || topic.topicObjs.Count == 0)
                    {
                        continue;
                    }

                    topicCount++;
                    string where = path + " N" + i + "/T" + j;
                    for (int a = 0; a < topic.topicObjs.Count; a++)
                    {
                        StepObjs step = topic.topicObjs[a];
                        Assert.IsNotNull(step, where + " step " + a + " 为空");
                        Assert.AreEqual(a, step.stepIndex, where + " stepIndex 必须连续");
                        if (step.stepObjs == null)
                        {
                            continue;
                        }

                        stepCount++;
                        for (int s = 0; s < step.stepObjs.Count; s++)
                        {
                            GameObject go = step.stepObjs[s];
                            Assert.IsNotNull(go, where + " step " + a + " 含空步骤对象");
                            TexCore_InteracterBase[] components =
                                go.GetComponents<TexCore_InteracterBase>();
                            bool underCanvas = go.GetComponentInParent<Canvas>(true) != null;
                            if (components.Length == 0)
                            {
                                Assert.IsTrue(underCanvas,
                                    where + " s" + a + " 世界空间步骤缺少交互组件: " + go.name);
                                continue;
                            }

                            for (int c = 0; c < components.Length; c++)
                            {
                                TexCore_InteracterBase item = components[c];
                                Assert.IsNotNull(item);
                                Assert.IsTrue(seenComponents.Add(item),
                                    where + " 同一报告器重复绑定: " + go.name);
                                Assert.IsNotNull(item.enterTopic,
                                    where + " s" + a + " 缺少 enterTopic: " + go.name);
                                Assert.AreEqual(step.stepIndex, item.enterTopic.enterStep,
                                    where + " s" + a + " enterTopic.enterStep 与 stepIndex 不一致: " + go.name);
                                Assert.AreEqual(node.nodePrefab, item.enterTopic.enterNode,
                                    where + " s" + a + " enterTopic.enterNode 与节点不一致: " + go.name);
                                Assert.AreEqual(topic.topicPrefab, item.enterTopic.enterTopic,
                                    where + " s" + a + " enterTopic.enterTopic 与题目不一致: " + go.name);
                            }

                            if (topic.topicObjs.Count > 1 && !underCanvas)
                            {
                                bool visibleObject = go.GetComponentInChildren<Renderer>(true) != null ||
                                                     go.GetComponentInChildren<Collider>(true) != null;
                                if (visibleObject)
                                {
                                    Assert.IsNotNull(go.GetComponent<TexCore_StepObjectState>(),
                                        where + " s" + a + " 多步骤世界物体缺少步骤显隐组件: " + go.name);
                                }
                            }
                        }
                    }
                }
            }

            Assert.Greater(topicCount, 0, path + " 没有非空题目");
            Assert.Greater(stepCount, 0, path + " 没有步骤");
        }
        finally
        {
            if (openedHere && scene.IsValid() && scene.isLoaded)
            {
                EditorSceneManager.CloseScene(scene, true);
            }
        }
    }
}
