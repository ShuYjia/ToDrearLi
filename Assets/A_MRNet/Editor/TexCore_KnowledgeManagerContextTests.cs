using System;
using System.IO;
using System.Linq;
using MixedReality.Toolkit.UX;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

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

            knowledge.ShowForContext("01服务器网络搭建");
            Assert.That(knowledge.PanelVisible, Is.True, "进入模块后知识库面板应显示。");
            Assert.That(knowledge.CurrentContextName, Is.EqualTo("01服务器网络搭建"));

            knowledge.ClosePanel();
            Assert.That(knowledge.PanelVisible, Is.False, "Close Button 必须能隐藏知识库面板。");
            Assert.That(knowledge.IsClosedForCurrentContext, Is.True);

            // 模拟同一上下文内 NodePanelBase / PanelTopicBase(isShow) 再次 OnEnable
            knowledge.ShowForContext("01服务器网络搭建");
            Assert.That(knowledge.PanelVisible, Is.False, "同一上下文的重复 OnEnable 不得重新打开面板。");
            Assert.That(knowledge.CurrentContextName, Is.EqualTo("01服务器网络搭建"),
                "保持隐藏时不应改写当前上下文。");
        });
    }

    [Test]
    public void SwitchContext_ReopensAndHideForContextFollowsRules()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);

            knowledge.ShowForContext("01服务器网络搭建");
            knowledge.ClosePanel();
            Assert.That(knowledge.PanelVisible, Is.False);

            knowledge.ShowForContext("02服务器系统安装");
            Assert.That(knowledge.PanelVisible, Is.True, "切换到新模块后应按既有规则重新显示。");
            Assert.That(knowledge.CurrentContextName, Is.EqualTo("02服务器系统安装"));
            Assert.That(knowledge.IsClosedForCurrentContext, Is.False);
            Assert.That(knowledge.headText.text, Is.EqualTo("服务器系统安装"));

            knowledge.HideForContext("05划线贴码");
            Assert.That(knowledge.PanelVisible, Is.False, "Panel_Operate 的隐藏入口应关闭面板。");
            knowledge.ShowForContext("05划线贴码");
            Assert.That(knowledge.PanelVisible, Is.False, "同一题目上下文内保持隐藏。");

            knowledge.ShowForContext("06货架安装");
            Assert.That(knowledge.PanelVisible, Is.True, "切换到新题目后按现有规则重新显示。");
            Assert.That(knowledge.headText.text, Is.EqualTo("货架安装"));
        });
    }

    [Test]
    public void ShowForContext_NullOrEmpty_DoesNothing()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);

            knowledge.ShowForContext("03RMS软件系统安装");
            knowledge.ShowForContext(null);
            knowledge.ShowForContext(string.Empty);
            Assert.That(knowledge.PanelVisible, Is.True);
            Assert.That(knowledge.CurrentContextName, Is.EqualTo("03RMS软件系统安装"));

            knowledge.HideForContext();
            Assert.That(knowledge.PanelVisible, Is.False);
        });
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
