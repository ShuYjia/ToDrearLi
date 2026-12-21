using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using NUnit.Framework;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// RMS 03/04 迁移结果校验：Config 与 Prefab 一致、旧场景/旧脚本不被引用、知识库示例正文已清除。
/// </summary>
public sealed class TexCore_Rms0304MigrationTests
{
    private const string ScenePath = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";
    private const string CourseName = "01货到人拣选电商仓储实施安装与调试实训系统";
    private const string BusinessRoot = "Assets/Resources/BusinessPrefabs/MR混合现实多人协作平台/" + CourseName;
    private const string LegacySceneGuid = "125630425dc7c234a829126c75ff24fd";
    private const string LegacySceneName = "MRTKsyncsuccess";

    private static readonly Dictionary<string, KeyValuePair<string, int>> ExpectedModules =
        new Dictionary<string, KeyValuePair<string, int>>
        {
            { "03RMS软件系统安装", new KeyValuePair<string, int>("01RMS软件系统安装步骤", 17) },
            { "04RMS系统导入地图", new KeyValuePair<string, int>("01RMS系统导入地图步骤", 4) }
        };

    [Test]
    public void Config_RmsModulesExposeMigratedTopics()
    {
        ConfigleData config = LoadConfig();
        Assert.That(config, Is.Not.Null);
        TexCore_DataClass course = config.datas.childData.Single(data => data.name == CourseName);

        foreach (KeyValuePair<string, KeyValuePair<string, int>> pair in ExpectedModules)
        {
            TexCore_DataClass module = course.childData.Single(data => data.name == pair.Key);
            CollectionAssert.AreEqual(new[] { "00介绍视频", pair.Value.Key },
                module.childData.Select(data => data.name).ToArray(),
                pair.Key + " 的 Config 题目顺序应与 Prefab 一致。");

            DataClass_Topic topicData = module.childData[1].selfDatas.OfType<DataClass_Topic>().Single();
            Assert.That(topicData.hintTexts, Has.Count.EqualTo(pair.Value.Value), pair.Key + " hintTexts 数量不符。");
            Assert.That(topicData.tasks, Has.Count.EqualTo(pair.Value.Value), pair.Key + " tasks 数量不符。");
            Assert.That(topicData.hintTexts, Has.None.Null.Or.Empty, pair.Key + " hintTexts 存在空文本。");
            Assert.That(topicData.topicType, Is.EqualTo(TopicType.模型操作));
        }

        Assert.That(AllDataNames(config.datas), Has.None.EqualTo("01待业务资料"),
            "Config 中不得残留占位题目 01待业务资料。");
    }

    [Test]
    public void ConfigAndMigratedPrefabs_DoNotReferenceLegacySceneOrScripts()
    {
        string configPath = Path.Combine(Application.dataPath, "StreamingAssets", "Config.xml");
        string configText = File.ReadAllText(configPath);
        Assert.That(configText.Contains(LegacySceneName), Is.False, "Config 不得引用旧同步场景。");
        Assert.That(configText.Contains(LegacySceneGuid), Is.False, "Config 不得引用旧同步场景。");

        List<string> prefabPaths = new List<string>();
        foreach (KeyValuePair<string, KeyValuePair<string, int>> pair in ExpectedModules)
        {
            string moduleDir = BusinessRoot + "/" + pair.Key;
            prefabPaths.Add(BusinessRoot + "/" + pair.Key + ".prefab");
            prefabPaths.Add(moduleDir + "/00介绍视频.prefab");
            string topicPath = moduleDir + "/" + pair.Value.Key + ".prefab";
            prefabPaths.Add(topicPath);
            string screenPath = moduleDir + "/" + (pair.Key.StartsWith("03", StringComparison.Ordinal) ? "BPF_RMSStepTeachingScreen.prefab" : "BPF_RMSMapEditorScreen.prefab");
            prefabPaths.Add(screenPath);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(topicPath), Is.Not.Null, "缺少题目 Prefab: " + topicPath);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(screenPath), Is.Not.Null, "缺少屏幕 Prefab: " + screenPath);
        }

        string[] forbiddenTokens = { LegacySceneGuid, LegacySceneName, "StepTesk", "SycObj", "DictationHandler", "Mirror" };
        foreach (string prefabPath in prefabPaths)
        {
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), Is.Not.Null, "Prefab 不存在: " + prefabPath);
            string fullPath = Path.Combine(Application.dataPath, "..", prefabPath);
            string text = File.ReadAllText(fullPath);
            foreach (string token in forbiddenTokens)
            {
                Assert.That(text.Contains(token), Is.False, prefabPath + " 不得引用旧场景/旧脚本: " + token);
            }
        }

        Assert.That(EditorBuildSettings.scenes.Any(scene => scene.path.Contains(LegacySceneName) && scene.enabled), Is.False,
            "旧同步场景不得加入/启用 Build Settings。");
    }

    [Test]
    public void LegacySceneAsset_StaysOutOfBuildSettings()
    {
        Assert.That(EditorBuildSettings.scenes.Any(scene => scene.path.EndsWith("04SingleplayerScene.unity", StringComparison.Ordinal) && scene.enabled),
            Is.False, "04SingleplayerScene 必须继续保持禁用。");
    }

    [Test]
    public void KnowledgeSampleTexts_AreRemoved()
    {
        WithScene(scene =>
        {
            KnowledgeManager knowledge = FindSceneComponent<KnowledgeManager>(scene);
            Assert.That(knowledge, Is.Not.Null);
            List<Node> nodes = knowledge.knowledges ?? new List<Node>();
            Assert.That(nodes, Has.None.Null);
            Assert.That(nodes.Any(node => node.name == "01服务器网络搭建" || node.name == "02软件系统安装"), Is.False,
                "知识库不得保留 01服务器网络搭建 / 02软件系统安装 示例条目。");
            IEnumerable<string> texts = nodes.SelectMany(node => node.data ?? new List<Data>())
                .Select(data => data != null ? data.data : null)
                .Where(text => text != null);
            Assert.That(texts.Any(text => text.Contains("DictationSubsystem")), Is.False,
                "知识库不得保留 MRTK3 DictationSubsystem 示例正文。");
            Assert.That(nodes, Is.Empty, "当前业务资源没有权威知识正文，示例数据已全部删除。");

            Assert.That(knowledge.headText, Is.Not.Null, "知识库缺少标题 TMP 组件。");
            Assert.That(knowledge.headText.text, Is.Empty, "知识库标题不得残留 Dictation 示例标题。");
            TMP_Text bodyText = knowledge.trxtRoot != null ? knowledge.trxtRoot.GetComponent<TMP_Text>() : null;
            Assert.That(bodyText, Is.Not.Null, "知识库正文根节点缺少 TMP 组件。");
            Assert.That(bodyText.text, Is.Empty, "知识库正文根节点不得残留 MRTK3 英文示例正文。");
        });
    }

    [Test]
    public void UiObjectsUnderCanvas_HaveNoManipulationComponents()
    {
        WithScene(scene =>
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                AssertUiHierarchyIsStatic(root.transform, "03SingleplayerScene");
            }
        });

        string[] roots = { "Assets/Resources/BusinessPrefabs", "Assets/Resources/TopicPrefabs" };
        foreach (string rootDir in roots)
        {
            if (!AssetDatabase.IsValidFolder(rootDir))
            {
                continue;
            }

            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { rootDir }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.That(prefab, Is.Not.Null, "无法加载 Prefab: " + path);
                AssertUiHierarchyIsStatic(prefab.transform, path);
            }
        }
    }

    private static void AssertUiHierarchyIsStatic(Transform root, string label)
    {
        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t.GetComponentInParent<Canvas>(true) == null)
            {
                continue;
            }

            GameObject go = t.gameObject;
            string location = label + "/" + go.name;
            Assert.That(go.GetComponent<ObjectManipulator>(), Is.Null,
                location + " 位于 Canvas 层级内，不得挂 ObjectManipulator。");
            Assert.That(go.GetComponent<BoundsControl>(), Is.Null,
                location + " 位于 Canvas 层级内，不得挂 BoundsControl。");
            Assert.That(go.GetComponent<ConstraintManager>(), Is.Null,
                location + " 位于 Canvas 层级内，不得挂 ConstraintManager。");
            Assert.That(go.GetComponent<MinMaxScaleConstraint>(), Is.Null,
                location + " 位于 Canvas 层级内，不得挂 MinMaxScaleConstraint。");
            if (go.name.Contains("BackPlate") || go.name.Contains("Backplate"))
            {
                Assert.That(go.GetComponent<Collider>(), Is.Null,
                    location + " 为 UI 背景板，不得保留碰撞体。");
            }
        }
    }

    [Test]
    public void RmsTopics_HoldOnResultPageAndExposeContinueButton()
    {
        foreach (KeyValuePair<string, KeyValuePair<string, int>> pair in ExpectedModules)
        {
            string moduleDir = BusinessRoot + "/" + pair.Key;
            string topicPath = moduleDir + "/" + pair.Value.Key + ".prefab";
            GameObject topicPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(topicPath);
            Assert.That(topicPrefab, Is.Not.Null, topicPath);
            Panel_Operate operate = topicPrefab.GetComponent<Panel_Operate>();
            Assert.That(operate, Is.Not.Null, topicPath);
            Assert.That(operate.isNextShow, Is.True,
                pair.Key + " 完成后应停留在结果页，由屏幕下一步按钮继续，而不是自动点击隐藏的下一步。");

            string screenPath = moduleDir + "/" + (pair.Key.StartsWith("03", StringComparison.Ordinal)
                ? "BPF_RMSStepTeachingScreen.prefab"
                : "BPF_RMSMapEditorScreen.prefab");
            GameObject screenPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(screenPath);
            TexCore_Rms0304ScreenController controller = screenPrefab.GetComponent<TexCore_Rms0304ScreenController>();
            Assert.That(controller, Is.Not.Null, screenPath);
            Assert.That(controller.continueButton, Is.Not.Null, screenPath + " 缺少完成后继续按钮。");
            Assert.That(controller.continueButton.name, Is.Not.EqualTo("下一步"),
                "继续按钮名称不得使用标准“下一步”，否则会被 03 场景策略隐藏。");
            Assert.That(controller.continueButton.GetComponent<TexCore_PressableButtonStep>(), Is.Null,
                "继续按钮不是步骤报告器，不得挂 TexCore_PressableButtonStep。");
            PressableButton pressable = controller.continueButton.GetComponent<PressableButton>();
            Assert.That(pressable, Is.Not.Null, screenPath + " 继续按钮缺少 PressableButton。");
            Assert.That(pressable.OnClicked.GetPersistentEventCount(), Is.EqualTo(1),
                screenPath + " 继续按钮应只有一条持久化回调。");
            Assert.That(pressable.OnClicked.GetPersistentTarget(0), Is.EqualTo(controller));
            Assert.That(pressable.OnClicked.GetPersistentMethodName(0), Is.EqualTo(nameof(TexCore_Rms0304ScreenController.ContinueToNext)));
        }
    }

    [Test]
    public void ScenePolicy_RmsResultPageHoldsAutoAdvance()
    {
        MethodInfo resolve = typeof(TexCore_03SceneFlowPolicy).GetMethod(
            "ResolveNextAdvance", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(resolve, Is.Not.Null);

        foreach (string rmsNodeName in new[] { "03RMS软件系统安装", "04RMS系统导入地图" })
        {
            AssertResolveMode(resolve, rmsNodeName, "None");
        }

        // 其它模块保持原有自动推进：最后一题完成 → ClickNext。
        AssertResolveMode(resolve, "05划线贴码", "ClickNext");
    }

    private static void AssertResolveMode(MethodInfo resolve, string nodeName, string expectedMode)
    {
        GameObject nodeRoot = new GameObject("Policy Node " + nodeName);
        GameObject topicRoot = new GameObject("Policy Topic " + nodeName);
        try
        {
            NodePanelBase node = nodeRoot.AddComponent<SpyNodePanel>();
            Panel_Operate operate = topicRoot.AddComponent<Panel_Operate>();
            TexCore_DataClass nodeData = new TexCore_DataClass { name = nodeName };
            TexCore_DataClass intro = new TexCore_DataClass { name = "00介绍视频", parent = nodeData };
            TexCore_DataClass stepTopic = new TexCore_DataClass { name = "01步骤题", parent = nodeData };
            nodeData.childData = new List<TexCore_DataClass> { intro, stepTopic };
            node.datas = nodeData;
            operate.datas = stepTopic;
            node.activeChild = operate;

            object mode = resolve.Invoke(null, new object[] { node, stepTopic.name });
            Assert.That(mode.ToString(), Is.EqualTo(expectedMode), nodeName + " 的自动推进决策不符。");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(topicRoot);
            UnityEngine.Object.DestroyImmediate(nodeRoot);
        }
    }

    private static ConfigleData LoadConfig()
    {
        string configPath = Path.Combine(Application.dataPath, "StreamingAssets", "Config.xml");
        return XmlSerializer.LoadFromXml(configPath, typeof(ConfigleData)) as ConfigleData;
    }

    private static List<string> AllDataNames(TexCore_DataClass root)
    {
        List<string> names = new List<string>();
        Stack<TexCore_DataClass> stack = new Stack<TexCore_DataClass>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            TexCore_DataClass current = stack.Pop();
            names.Add(current.name);
            if (current.childData == null) continue;
            foreach (TexCore_DataClass child in current.childData)
            {
                stack.Push(child);
            }
        }
        return names;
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
