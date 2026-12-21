using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using NUnit.Framework;
using TMPro;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 知识库面板统一上下文接口的 EditMode 验证：
/// 关闭按钮绑定、关闭后同上下文保持隐藏、切换上下文按既有规则重新显示。
/// </summary>
public sealed class TexCore_KnowledgeManagerContextTests
{
    private const string ScenePath = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";

    [Test]
    public void CloseButton_IsBoundToKnowledgeManagerClosePanel()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);

            PressableButton closeButton = knowledge.GetComponentsInChildren<PressableButton>(true)
                .Single(button => button.name == "Close Button");
            Assert.That(closeButton.OnClicked.GetPersistentEventCount(), Is.EqualTo(1),
                "Close Button 只能保留一条持久化回调，不能重复叠加监听。");
            Assert.That(closeButton.OnClicked.GetPersistentTarget(0), Is.EqualTo(knowledge),
                "Close Button 必须调用 KnowledgeManager 的统一关闭接口。");
            Assert.That(closeButton.OnClicked.GetPersistentMethodName(0), Is.EqualTo(nameof(KnowledgeManager.ClosePanel)));
        });
    }

    [Test]
    public void PanelRoot_IsTheKnowledgeChild_AndVisibilityMatchesActive()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            Assert.That(knowledge.transform.childCount, Is.GreaterThan(0));
            Assert.That(knowledge.PanelRoot, Is.EqualTo(knowledge.transform.GetChild(0).gameObject));
            Assert.That(knowledge.PanelVisible, Is.EqualTo(knowledge.PanelRoot.activeSelf));
        });
    }

    [Test]
    public void ClosePanel_HidesPanel_AndSameContextOnEnableKeepsItHidden()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            List<Node> original = knowledge.knowledges;
            ResetKnowledgeState(knowledge);
            try
            {
                knowledge.knowledges = new List<Node> { CreateTestNode("01服务器网络搭建", "测试知识正文") };
                knowledge.ShowForContext("01服务器网络搭建");
                Assert.That(knowledge.PanelVisible, Is.True, "有知识数据时进入模块应显示面板。");
                Assert.That(knowledge.CurrentContextName, Is.EqualTo("01服务器网络搭建"));

                knowledge.ClosePanel();
                Assert.That(knowledge.PanelVisible, Is.False, "Close Button 必须能隐藏知识库面板。");
                Assert.That(knowledge.IsClosedForCurrentContext, Is.True);

                // 模拟同一上下文内 NodePanelBase / PanelTopicBase(isShow) 再次 OnEnable
                knowledge.ShowForContext("01服务器网络搭建");
                Assert.That(knowledge.PanelVisible, Is.False, "同一上下文的重复 OnEnable 不得重新打开面板。");
                Assert.That(knowledge.CurrentContextName, Is.EqualTo("01服务器网络搭建"),
                    "保持隐藏时不应改写当前上下文。");
            }
            finally
            {
                knowledge.knowledges = original;
                ResetKnowledgeState(knowledge);
            }
        });
    }

    [Test]
    public void SwitchContext_ReopensAndHideForContextFollowsRules()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            List<Node> original = knowledge.knowledges;
            ResetKnowledgeState(knowledge);
            try
            {
                knowledge.knowledges = new List<Node>
                {
                    CreateTestNode("01服务器网络搭建", "模块一"),
                    CreateTestNode("02服务器系统安装", "模块二"),
                    CreateTestNode("05划线贴码", "题目五"),
                    CreateTestNode("06货架安装", "题目六")
                };
                knowledge.ShowForContext("01服务器网络搭建");
                knowledge.ClosePanel();
                Assert.That(knowledge.PanelVisible, Is.False);

                knowledge.ShowForContext("02服务器系统安装");
                Assert.That(knowledge.PanelVisible, Is.True, "切换到有数据的新模块后应重新显示。");
                Assert.That(knowledge.CurrentContextName, Is.EqualTo("02服务器系统安装"));
                Assert.That(knowledge.IsClosedForCurrentContext, Is.False);
                Assert.That(knowledge.headText.text, Is.EqualTo("服务器系统安装"));

                knowledge.HideForContext("05划线贴码");
                Assert.That(knowledge.PanelVisible, Is.False, "Panel_Operate 的隐藏入口应关闭面板。");
                knowledge.ShowForContext("05划线贴码");
                Assert.That(knowledge.PanelVisible, Is.False, "同一题目上下文内保持隐藏。");

                knowledge.ShowForContext("06货架安装");
                Assert.That(knowledge.PanelVisible, Is.True, "切换到有数据的新题目后应重新显示。");
                Assert.That(knowledge.headText.text, Is.EqualTo("货架安装"));
            }
            finally
            {
                knowledge.knowledges = original;
                ResetKnowledgeState(knowledge);
            }
        });
    }

    [Test]
    public void ShowForContext_NullOrEmpty_DoesNothing()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            List<Node> original = knowledge.knowledges;
            ResetKnowledgeState(knowledge);
            try
            {
                knowledge.knowledges = new List<Node> { CreateTestNode("03RMS软件系统安装", "RMS 知识") };
                knowledge.ShowForContext("03RMS软件系统安装");
                knowledge.ShowForContext(null);
                knowledge.ShowForContext(string.Empty);
                Assert.That(knowledge.PanelVisible, Is.True);
                Assert.That(knowledge.CurrentContextName, Is.EqualTo("03RMS软件系统安装"));

                knowledge.HideForContext();
                Assert.That(knowledge.PanelVisible, Is.False);
            }
            finally
            {
                knowledge.knowledges = original;
                ResetKnowledgeState(knowledge);
            }
        });
    }

    [Test]
    public void ShowForContext_WithoutKnowledgeData_KeepsPanelHidden()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            Assert.That(knowledge.knowledges == null || knowledge.knowledges.Count == 0, Is.True,
                "当前业务场景不应保留示例知识数据。");

            ResetKnowledgeState(knowledge);
            knowledge.ShowForContext("01服务器网络搭建");
            Assert.That(knowledge.PanelVisible, Is.False, "没有知识数据时面板必须保持隐藏。");
            Assert.That(knowledge.PanelRoot.activeSelf, Is.False);

            TMP_Text rootText = knowledge.trxtRoot != null ? knowledge.trxtRoot.GetComponent<TMP_Text>() : null;
            Assert.That(rootText, Is.Not.Null, "知识库正文根节点应保留 TMP 组件。");
            Assert.That(rootText.text, Is.Empty, "正文根节点不得残留 MRTK3 英文示例文本。");
            Assert.That(rootText.text.Contains("MRTK3 allows"), Is.False);
            ResetKnowledgeState(knowledge);
        });
    }

    [Test]
    public void KnowledgePanel_HasNoManipulationComponents_AndCloseButtonIsFirstRayHit()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);

            Transform backPlate = knowledge.PanelRoot.transform.Cast<Transform>()
                .FirstOrDefault(child => child.name == "BackPlate");
            Assert.That(backPlate, Is.Not.Null, "知识库面板缺少 BackPlate。");
            Assert.That(backPlate.GetComponent<ObjectManipulator>(), Is.Null, "BackPlate 不得再挂 ObjectManipulator。");
            Assert.That(backPlate.GetComponent<ConstraintManager>(), Is.Null, "BackPlate 不得再挂 ConstraintManager。");
            Assert.That(backPlate.GetComponent<MinMaxScaleConstraint>(), Is.Null, "BackPlate 不得再挂 MinMaxScaleConstraint。");
            Assert.That(backPlate.GetComponent<Collider>(), Is.Null, "BackPlate 不得再保留碰撞体。");
            Assert.That(backPlate.gameObject.layer, Is.EqualTo(LayerMask.NameToLayer("UI")),
                "BackPlate 应位于 UI 层。");

            PressableButton closeButton = knowledge.GetComponentsInChildren<PressableButton>(true)
                .Single(button => button.name == "Close Button");
            BoxCollider closeCollider = closeButton.GetComponent<BoxCollider>();
            Assert.That(closeCollider, Is.Not.Null, "Close Button 依赖 BoxCollider 物理射线命中。");

            List<Node> original = knowledge.knowledges;
            ResetKnowledgeState(knowledge);
            try
            {
                knowledge.knowledges = new List<Node> { CreateTestNode("01服务器网络搭建", "测试正文") };
                knowledge.ShowForContext("01服务器网络搭建");
                Assert.That(knowledge.PanelVisible, Is.True);
                Physics.SyncTransforms();

                Vector3 forward = knowledge.transform.forward;
                Vector3 origin = closeCollider.bounds.center - forward * 0.05f;
                RaycastHit[] hits = Physics.RaycastAll(origin, forward, 0.2f, ~0, QueryTriggerInteraction.Ignore);
                Assert.That(hits.Length, Is.GreaterThan(0), "Close Button 前方无物理射线命中。");
                RaycastHit first = hits.OrderBy(hit => hit.distance).First();
                Assert.That(first.collider, Is.EqualTo(closeCollider),
                    "Close Button 前方首个命中必须是其自身碰撞体（不得被 BackPlate 等遮挡）。");
            }
            finally
            {
                knowledge.knowledges = original;
                ResetKnowledgeState(knowledge);
            }
        });
    }

    /// <summary>
    /// 测试共享已加载场景时重置面板上下文状态、残留子物体与文本，避免用例间互相污染。
    /// </summary>
    private static void ResetKnowledgeState(KnowledgeManager knowledge)
    {
        knowledge.HideForContext("__test_reset__");
        knowledge.ShowForContext("__test_reset_clear__");
        knowledge.HideForContext("__test_reset__");

        if (knowledge.headText != null)
        {
            knowledge.headText.text = string.Empty;
        }

        TMP_Text rootText = knowledge.trxtRoot != null ? knowledge.trxtRoot.GetComponent<TMP_Text>() : null;
        if (rootText != null)
        {
            rootText.text = string.Empty;
        }
    }

    private static Node CreateTestNode(string name, string text)
    {
        return new Node
        {
            name = name,
            data = new List<Data> { new Data { type = DataType.纯文本, data = text } }
        };
    }

    /// <summary>
    /// 防止回退：业务脚本不得再直接通过 GetChild(0) 操作知识库面板显隐。
    /// </summary>
    [Test]
    public void NoDirectPanelToggleOutsideKnowledgeManager()
    {
        string[] guardedFiles =
        {
            "Assets/A_MRNet/ProgramResources/ProgramResources/BusinessLogic/NodeScripts/NodePanelBase.cs",
            "Assets/A_MRNet/ProgramResources/ProgramResources/BusinessLogic/Topic/PanelTopicBase.cs",
            "Assets/A_MRNet/ProgramResources/ProgramResources/BusinessLogic/Topic/Panel_Operate.cs",
            "Assets/A_MRNet/ProgramResources/ProgramResources/Single/TexCore_Character.cs"
        };

        foreach (string relativePath in guardedFiles)
        {
            string fullPath = Path.Combine(Application.dataPath, "..", relativePath);
            Assert.That(File.Exists(fullPath), Is.True, "缺少受保护脚本: " + relativePath);
            string source = File.ReadAllText(fullPath);
            Assert.That(source.Contains("KnowledgeManager.Self.transform.GetChild(0)"), Is.False,
                relativePath + " 不得再直接操作知识库面板根节点，应调用 KnowledgeManager 统一接口。");
        }
    }

    private static void WithScene(Action<Scene> verify)
    {
        Scene scene = SceneManager.GetSceneByPath(ScenePath);
        bool closeAfterTest = !scene.IsValid() || !scene.isLoaded;
        if (closeAfterTest)
        {
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
        }

        try
        {
            verify(scene);
        }
        finally
        {
            if (closeAfterTest && scene.IsValid() && scene.isLoaded)
            {
                EditorSceneManager.CloseScene(scene, true);
            }
        }
    }

    private static T FindSceneComponent<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            T component = root.GetComponentInChildren<T>(true);
            if (component != null)
            {
                return component;
            }
        }

        return null;
    }
}
