using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MixedReality.Toolkit.UX;
using TMPro;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// RMS 03/04 课程模块迁移构建器（幂等，可重复执行）：
/// 把旧场景 MRTKsyncsuccess.unity 中 SHIXUN/LSL_RMS_Install 与 SHIXUN/LSL_RMS_Import 的文字页面/步骤
/// 转换为当前 BPF/TexCore 的题目 Prefab、屏幕 Prefab 与 03 场景步骤树，并恢复主线入口与 Config。
/// 旧 Mirror、SycObj、旧场景管理器、旧输入管理器、StepTesk/DictationHandler 均不迁入。
/// </summary>
public static class TexCore_Rms0304Migration
{
    private const string ScenePath = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";
    private const string CourseName = "01货到人拣选电商仓储实施安装与调试实训系统";
    private const string BusinessRoot = "Assets/Resources/BusinessPrefabs/MR混合现实多人协作平台/" + CourseName;
    private const string Module03 = "03RMS软件系统安装";
    private const string Module04 = "04RMS系统导入地图";
    private const string Topic03 = "01RMS软件系统安装步骤";
    private const string Topic04 = "01RMS系统导入地图步骤";
    private const string IntroTopic = "00介绍视频";
    private const string PlaceholderTopic = "01待业务资料";
    private const string Screen03Name = "BPF_RMSStepTeachingScreen";
    private const string Screen04Name = "BPF_RMSMapEditorScreen";
    private const string TemplateTopicPath = BusinessRoot + "/02服务器系统安装/03系统安装操作.prefab";
    private const string ModulePrefab03Path = BusinessRoot + "/" + Module03 + ".prefab";
    private const string ModulePrefab04Path = BusinessRoot + "/" + Module04 + ".prefab";

    private static readonly string[] AllowedModules =
    {
        "01服务器网络搭建", "02服务器系统安装", "03RMS软件系统安装", "04RMS系统导入地图",
        "05划线贴码", "06货架安装", "07播种墙安装", "08充电桩安装", "09机器人入场", "10货架入场", "11流程测试"
    };

    // 旧场景 SHIXUN/LSL_RMS_Install/TextTeaching/Step1..Step17 的 Text (TMP) 原文
    private static readonly string[] Hints03 =
    {
        "开始远程安装RMS系统请打开MobaXterm远程工具。",
        "在MobaXterm工具中输入IP地址，IP地址为虚拟机上的IP。",
        "用SSH 连接服务器(IP 地址:用户名root，端口 22，密码参考前面安装服务器系统时设置的密码、IP地址参考前面安装服务器系统时设置的IP，用户名同理)",
        "将以下文件拖拽上传服务器/tmp目录下。",
        "执行命令:cd /tmp 进入 tmp 目录。",
        "执行命令: tar -zxvf Init.tar.gz 解压文件，等待解压文件完成。",
        "执行命令: sh init.sh 安装运行环境,等待运行环境安装完成。",
        "执行命令: q 退出应用服务初始化。",
        "执行命令: cd /tmp 进入 tmp 目录。",
        "执行命令: unrar x soft.rar 解压 soft.rar 文件。",
        "执行命令:cd /软件 进入软件目录。",
        "执行命令: cd liquibase-3.6.2 进入数据库软件配置数据库为最高权限。",
        "执行命令:cd.. 返回上级目录。",
        "执行命令:sh auto_upgrade.sh 执行 auto_upgrade.sh环境。",
        "以下步骤重复都是进入到某盘给数据库设置最高权限增删改查。",
        "执行命令usr/local/geekplus/script_tools/tomcat_manager.pyrestart tomcat-rms 启动 RMS 系统。",
        "检测 RMS 是否安装成功，向RMS 发送消息，收到回复则表示此步成功。"
    };

    // 旧场景 SHIXUN/LSL_RMS_Import/Introduction 页 1..4 的标题/正文
    private static readonly string[] Hints04 =
    {
        "MapEditor介绍",
        "请使用MapEditor，规划与现实空间仓库地图。",
        "请移步至现实电脑。将规划好的地图上传至WCS系统上。",
        "根据后台发送的消息整体仓库的参照模型，摆放在现实空间"
    };

    private static readonly string[] Tasks03 = BuildTasks("RMS03", Hints03.Length, "RMS03_Step17_检测");
    private static readonly string[] Tasks04 = BuildTasks("RMS04", Hints04.Length, null);

    [MenuItem("TexCore/RMS 03-04 Migration/Rebuild All")]
    public static void RebuildAllMenu()
    {
        string report = RebuildAll();
        Debug.Log("[RMS0304Migration] " + report);
    }

    public static string RebuildAll()
    {
        Scene scene = EnsureSceneLoaded();
        GameObject[] sceneRoots = scene.GetRootGameObjects();
        Transform interactCourse = FindCourseRoot(sceneRoots, "有交互物体");
        Transform passiveCourse = FindCourseRoot(sceneRoots, "无交互物体");
        if (interactCourse == null || passiveCourse == null)
        {
            throw new InvalidOperationException("03 场景缺少 有交互物体/无交互物体 课程根节点。");
        }

        Transform module03Root = interactCourse.Find(Module03);
        Transform module04Root = interactCourse.Find(Module04);
        if (module03Root == null || module04Root == null)
        {
            throw new InvalidOperationException("03 场景 有交互物体 下缺少 RMS 03/04 模块根节点。");
        }

        // 1. 题目 Prefab（替代占位 01待业务资料）
        string topic03Path = BusinessRoot + "/" + Module03 + "/" + Topic03 + ".prefab";
        string topic04Path = BusinessRoot + "/" + Module04 + "/" + Topic04 + ".prefab";
        BuildTopicPrefab(topic03Path, Topic03, Hints03, Tasks03);
        BuildTopicPrefab(topic04Path, Topic04, Hints04, Tasks04);
        UpdateModulePrefab(ModulePrefab03Path, Topic03);
        UpdateModulePrefab(ModulePrefab04Path, Topic04);
        DeleteAssetIfExists(BusinessRoot + "/" + Module03 + "/" + PlaceholderTopic + ".prefab");
        DeleteAssetIfExists(BusinessRoot + "/" + Module04 + "/" + PlaceholderTopic + ".prefab");
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        GameObject module03Asset = AssetDatabase.LoadAssetAtPath<GameObject>(ModulePrefab03Path);
        GameObject module04Asset = AssetDatabase.LoadAssetAtPath<GameObject>(ModulePrefab04Path);
        GameObject topic03Asset = AssetDatabase.LoadAssetAtPath<GameObject>(topic03Path);
        GameObject topic04Asset = AssetDatabase.LoadAssetAtPath<GameObject>(topic04Path);
        if (module03Asset == null || module04Asset == null || topic03Asset == null || topic04Asset == null)
        {
            throw new InvalidOperationException("RMS 03/04 题目或模块 Prefab 未能加载。");
        }

        // 2. 屏幕 Prefab + 场景实例（按钮挂 TexCore_PressableButtonStep）
        GameObject[] buttons03 = BuildScreen(interactCourse, module03Root, Module03, Screen03Name, Topic03, "步骤教学", Hints03, Tasks03, module03Asset, topic03Asset, true);
        GameObject[] buttons04 = BuildScreen(interactCourse, module04Root, Module04, Screen04Name, Topic04, "步骤提示", Hints04, Tasks04, module04Asset, topic04Asset, false);

        // 3. 启用两棵树中的模块根节点（03/04 恢复；11 流程测试保持已启用状态）
        EnableModuleRoot(passiveCourse, Module03);
        EnableModuleRoot(passiveCourse, Module04);
        EnableModuleRoot(passiveCourse, "11流程测试");
        EnableModuleRoot(interactCourse, Module03);
        EnableModuleRoot(interactCourse, Module04);
        EnableModuleRoot(interactCourse, "11流程测试");

        // 4. 步骤树
        TexCore_StepObj stepObj = FindInScene<TexCore_StepObj>(scene);
        if (stepObj == null) throw new InvalidOperationException("03 场景缺少 TexCore_StepObj。");
        BindModuleSteps(stepObj, Module03, Topic03, topic03Path, buttons03);
        BindModuleSteps(stepObj, Module04, Topic04, topic04Path, buttons04);
        EditorUtility.SetDirty(stepObj);

        // 5. 主菜单允许列表（按 Config 顺序）
        TexCore_HeadMenu headMenu = FindInScene<TexCore_HeadMenu>(scene);
        if (headMenu == null) throw new InvalidOperationException("03 场景缺少 TexCore_HeadMenu。");
        ApplyAllowedModules(headMenu);
        EditorUtility.SetDirty(headMenu);

        // 6. 知识库：清理示例正文 + Close Button 绑定统一接口
        KnowledgeManager knowledge = FindInScene<KnowledgeManager>(scene);
        if (knowledge == null) throw new InvalidOperationException("03 场景缺少 KnowledgeManager。");
        CleanupKnowledge(knowledge);
        BindKnowledgeCloseButton(knowledge);
        EditorUtility.SetDirty(knowledge);

        // 7. 保存并重新生成 Config.xml
        EditorSceneManager.MarkSceneDirty(scene);
        EditorSceneManager.SaveScene(scene);
        AssetDatabase.SaveAssets();
        RegenerateConfig(scene);
        AssetDatabase.Refresh();

        return "RMS 03/04 migration finished: steps03=" + buttons03.Length + " steps04=" + buttons04.Length +
               " topic03=" + topic03Path + " topic04=" + topic04Path;
    }

    // ------------------------------------------------------------------ topics

    private static void BuildTopicPrefab(string topicPath, string topicName, string[] hints, string[] tasks)
    {
        DeleteAssetIfExists(topicPath);
        if (!AssetDatabase.CopyAsset(TemplateTopicPath, topicPath))
        {
            throw new InvalidOperationException("无法复制操作题模板: " + TemplateTopicPath);
        }

        GameObject root = PrefabUtility.LoadPrefabContents(topicPath);
        try
        {
            root.name = topicName;
            Panel_Operate op = root.GetComponent<Panel_Operate>();
            if (op == null) throw new InvalidOperationException("操作题模板缺少 Panel_Operate。");

            op.datas.name = topicName;
            op.isShow = false;
            op.isHeadline = false;
            // 完成后先停留在结果页（屏幕“下一步”按钮继续），不自动点题目内隐藏的“下一步”
            op.isNextShow = true;

            DataClass_Topic topicData = op.topicData;
            if (topicData == null) throw new InvalidOperationException("操作题模板缺少 topicData。");
            topicData.topicType = TopicType.模型操作;
            topicData.score = 0;
            topicData.tasks = new List<string>(tasks);
            topicData.rightTasks = string.Join("_", tasks);
            topicData.hintTexts = new List<string>(hints);
            topicData.hintAudios = Enumerable.Repeat(string.Empty, hints.Length).ToList();

            TexCore_StepVoiceProfile voice = root.GetComponent<TexCore_StepVoiceProfile>();
            if (voice != null)
            {
                voice.stepAudioClips = Enumerable.Repeat<AudioClip>(null, hints.Length).ToList();
            }

            PrefabUtility.SaveAsPrefabAsset(root, topicPath);
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    private static void UpdateModulePrefab(string modulePrefabPath, string topicName)
    {
        GameObject root = PrefabUtility.LoadPrefabContents(modulePrefabPath);
        try
        {
            NodePanelBase node = root.GetComponent<NodePanelBase>();
            if (node == null) throw new InvalidOperationException("模块 Prefab 缺少 NodePanelBase: " + modulePrefabPath);

            node.datas.childData = new List<TexCore_DataClass>
            {
                new TexCore_DataClass { name = IntroTopic, selfDatas = new List<SelfDataBase>(), childData = new List<TexCore_DataClass>() },
                new TexCore_DataClass { name = topicName, selfDatas = new List<SelfDataBase>(), childData = new List<TexCore_DataClass>() }
            };
            PrefabUtility.SaveAsPrefabAsset(root, modulePrefabPath);
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    // ------------------------------------------------------------------ screens

    private static GameObject[] BuildScreen(
        Transform interactCourse,
        Transform moduleRoot,
        string moduleName,
        string screenName,
        string topicName,
        string pageTitle,
        string[] hints,
        string[] tasks,
        GameObject nodeAsset,
        GameObject topicAsset,
        bool withResultPages)
    {
        Transform referenceScreen = interactCourse.Find("02服务器系统安装/BPF_ServerInstallScreen");
        if (referenceScreen == null) throw new InvalidOperationException("找不到 02 参考屏幕 BPF_ServerInstallScreen。");
        Transform referenceCanvas = referenceScreen.Find("ServerInstallCanvas");
        Transform referenceButton = referenceCanvas.Find("Page_01_BootMenu/SYS_01_PressF11");
        if (referenceCanvas == null || referenceButton == null) throw new InvalidOperationException("找不到参考 Canvas 或参考按钮。");

        KnowledgeManager knowledge = UnityEngine.Object.FindObjectOfType<KnowledgeManager>(true);
        TMP_FontAsset font = knowledge != null && knowledge.headText != null ? knowledge.headText.font : null;
        if (font == null)
        {
            TextMeshProUGUI anyText = UnityEngine.Object.FindObjectOfType<TextMeshProUGUI>(true);
            font = anyText != null ? anyText.font : null;
        }

        string prefabPath = BusinessRoot + "/" + moduleName + "/" + screenName + ".prefab";
        DeleteAssetIfExists(prefabPath);

        Transform existingInstance = moduleRoot.Find(screenName);
        if (existingInstance != null) UnityEngine.Object.DestroyImmediate(existingInstance.gameObject);

        GameObject root = new GameObject(screenName);
        root.transform.SetParent(moduleRoot, false);
        root.transform.localPosition = Vector3.zero;
        root.transform.localRotation = Quaternion.identity;
        root.transform.localScale = Vector3.one;

        GameObject canvasGo = UnityEngine.Object.Instantiate(referenceCanvas.gameObject, root.transform, false);
        canvasGo.name = "RMSStepCanvas";
        for (int i = canvasGo.transform.childCount - 1; i >= 0; i--)
        {
            UnityEngine.Object.DestroyImmediate(canvasGo.transform.GetChild(i).gameObject);
        }

        // 面板底板
        GameObject panel = CreateRect("Panel", canvasGo.transform, new Vector2(0f, 0f), new Vector2(140f, 140f));
        Image panelImage = panel.AddComponent<Image>();
        panelImage.sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Background.psd");
        panelImage.type = Image.Type.Sliced;
        panelImage.color = new Color(0.06f, 0.13f, 0.30f, 0.94f);
        panelImage.raycastTarget = false;

        TextMeshProUGUI titleTmp = CreateText("TitleText", canvasGo.transform, font, pageTitle, 9f, TextAlignmentOptions.Center, new Vector2(0f, 54f), new Vector2(132f, 16f));
        TextMeshProUGUI bodyTmp = CreateText("BodyText", canvasGo.transform, font, string.Empty, 5.5f, TextAlignmentOptions.TopLeft, new Vector2(0f, -2f), new Vector2(128f, 80f));

        GameObject successGo = null;
        GameObject failGo = null;
        if (withResultPages)
        {
            TextMeshProUGUI successTmp = CreateText("InstallSuccessText", canvasGo.transform, font, "RMS安装成功", 10f, TextAlignmentOptions.Center, new Vector2(0f, 0f), new Vector2(130f, 24f));
            successGo = successTmp.gameObject;
            TextMeshProUGUI failTmp = CreateText("InstallFailText", canvasGo.transform, font, "RMS安装失败", 10f, TextAlignmentOptions.Center, new Vector2(0f, 0f), new Vector2(130f, 24f));
            failGo = failTmp.gameObject;
            successGo.SetActive(false);
            failGo.SetActive(false);
        }

        GameObject[] buttonObjects = new GameObject[tasks.Length];
        for (int i = 0; i < tasks.Length; i++)
        {
            GameObject buttonGo = UnityEngine.Object.Instantiate(referenceButton.gameObject, canvasGo.transform, false);
            buttonGo.name = tasks[i];
            buttonGo.SetActive(true);
            RectTransform rt = buttonGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(0f, -54f);
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one;

            // 旧 02 屏幕按钮自带的 InteracterEvent 与残余持久化回调可能引用 02 对象，迁到 RMS 屏时去掉，仅保留 PressableButtonStep
            TexCore_InteracterEvent legacyEvent = buttonGo.GetComponent<TexCore_InteracterEvent>();
            if (legacyEvent != null) UnityEngine.Object.DestroyImmediate(legacyEvent);
            ClearClickListeners(buttonGo.GetComponent<PressableButton>());

            Transform labelTransform = buttonGo.transform.Find("Frontplate/AnimatedContent/Text");
            TextMeshProUGUI label = labelTransform != null ? labelTransform.GetComponent<TextMeshProUGUI>() : null;
            if (label != null) label.text = i == tasks.Length - 1 && tasks[i].EndsWith("_检测", StringComparison.Ordinal) ? "检测" : "下一步";

            TexCore_PressableButtonStep step = buttonGo.GetComponent<TexCore_PressableButtonStep>();
            if (step == null) step = buttonGo.AddComponent<TexCore_PressableButtonStep>();
            foreach (TexCore_InteracterBase interacter in buttonGo.GetComponents<TexCore_InteracterBase>())
            {
                if (interacter != null)
                {
                    interacter.enterTopic = new EnterTopic(nodeAsset, topicAsset, i);
                    EditorUtility.SetDirty(interacter);
                }
            }
            step.enabled = true;

            buttonObjects[i] = buttonGo;
        }

        // 完成后显示的“下一步”按钮：复用步骤按钮外观；名称避开 03 场景策略
        // 隐藏/拦截的标准“下一步”按钮名，由控制器沿现有节点推进规则继续。
        GameObject continueGo = UnityEngine.Object.Instantiate(referenceButton.gameObject, canvasGo.transform, false);
        continueGo.name = "ContinueButton";
        RectTransform continueRt = continueGo.GetComponent<RectTransform>();
        continueRt.anchorMin = new Vector2(0.5f, 0.5f);
        continueRt.anchorMax = new Vector2(0.5f, 0.5f);
        continueRt.pivot = new Vector2(0.5f, 0.5f);
        continueRt.anchoredPosition = new Vector2(0f, -54f);
        continueRt.localRotation = Quaternion.identity;
        continueRt.localScale = Vector3.one;
        TexCore_InteracterEvent continueLegacyEvent = continueGo.GetComponent<TexCore_InteracterEvent>();
        if (continueLegacyEvent != null) UnityEngine.Object.DestroyImmediate(continueLegacyEvent);
        TexCore_PressableButtonStep continueLegacyStep = continueGo.GetComponent<TexCore_PressableButtonStep>();
        if (continueLegacyStep != null) UnityEngine.Object.DestroyImmediate(continueLegacyStep);
        ClearClickListeners(continueGo.GetComponent<PressableButton>());
        Transform continueLabelTransform = continueGo.transform.Find("Frontplate/AnimatedContent/Text");
        TextMeshProUGUI continueLabel = continueLabelTransform != null ? continueLabelTransform.GetComponent<TextMeshProUGUI>() : null;
        if (continueLabel != null) continueLabel.text = "下一步";
        continueGo.SetActive(false);

        TexCore_Rms0304ScreenController controller = root.AddComponent<TexCore_Rms0304ScreenController>();
        controller.nodeName = moduleName;
        controller.topicName = topicName;
        controller.pageTitle = pageTitle;
        controller.viewport = canvasGo;
        controller.titleText = titleTmp;
        controller.bodyText = bodyTmp;
        controller.stepButtons = buttonObjects;
        controller.successPage = successGo;
        controller.failPage = failGo;
        controller.continueButton = continueGo;

        PressableButton continuePressable = continueGo.GetComponent<PressableButton>();
        if (continuePressable == null) throw new InvalidOperationException("参考按钮缺少 PressableButton。");
        UnityEventTools.AddVoidPersistentListener(continuePressable.OnClicked, controller.ContinueToNext);

        // 进入对应题目之前由控制器保持隐藏，避免其他模块看到本屏幕
        canvasGo.SetActive(false);

        PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
        UnityEngine.Object.DestroyImmediate(root);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        if (prefabAsset == null) throw new InvalidOperationException("屏幕 Prefab 保存失败: " + prefabPath);

        GameObject instance = (GameObject)PrefabUtility.InstantiatePrefab(prefabAsset, moduleRoot);
        instance.name = screenName;
        instance.transform.localPosition = Vector3.zero;
        instance.transform.localRotation = Quaternion.identity;
        instance.transform.localScale = Vector3.one;
        EditorUtility.SetDirty(instance);

        TexCore_PressableButtonStep[] steps = instance.GetComponentsInChildren<TexCore_PressableButtonStep>(true);
        GameObject[] result = new GameObject[tasks.Length];
        for (int i = 0; i < tasks.Length; i++)
        {
            TexCore_PressableButtonStep found = steps.FirstOrDefault(s => s.gameObject.name == tasks[i]);
            if (found == null) throw new InvalidOperationException("屏幕实例缺少步骤按钮: " + tasks[i]);
            result[i] = found.gameObject;
        }
        return result;
    }

    private static void ClearClickListeners(PressableButton button)
    {
        if (button == null) throw new InvalidOperationException("按钮缺少 PressableButton。");
        SerializedObject serializedButton = new SerializedObject(button);
        SerializedProperty calls = serializedButton.FindProperty("<OnClicked>k__BackingField.m_PersistentCalls.m_Calls");
        if (calls == null)
        {
            throw new InvalidOperationException("找不到 PressableButton.OnClicked 持久化回调: " + button.name);
        }
        calls.ClearArray();
        serializedButton.ApplyModifiedPropertiesWithoutUndo();
    }

    private static GameObject CreateRect(string name, Transform parent, Vector2 anchoredPos, Vector2 size)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        RectTransform rt = go.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;
        rt.localRotation = Quaternion.identity;
        rt.localScale = Vector3.one;
        return go;
    }

    private static TextMeshProUGUI CreateText(string name, Transform parent, TMP_FontAsset font, string text, float fontSize, TextAlignmentOptions alignment, Vector2 anchoredPos, Vector2 size)
    {
        GameObject go = CreateRect(name, parent, anchoredPos, size);
        TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
        if (font != null) tmp.font = font;
        tmp.text = text;
        tmp.fontSize = fontSize;
        tmp.alignment = alignment;
        tmp.color = Color.white;
        tmp.enableWordWrapping = true;
        tmp.raycastTarget = false;
        return tmp;
    }

    // ------------------------------------------------------------------ scene step tree / menu / knowledge

    private static void BindModuleSteps(TexCore_StepObj stepObj, string moduleName, string topicName, string topicPath, GameObject[] buttons)
    {
        if (stepObj.interacterObjs == null) stepObj.interacterObjs = new List<NodeObjs>();
        NodeObjs node = stepObj.interacterObjs.FirstOrDefault(n => n != null && n.nodePrefab != null && n.nodePrefab.name == moduleName);
        if (node == null) throw new InvalidOperationException("步骤树缺少节点: " + moduleName);

        string introPath = BusinessRoot + "/" + moduleName + "/" + IntroTopic + ".prefab";
        GameObject introPrefab = node.nodeObjs != null && node.nodeObjs.Count > 0 && node.nodeObjs[0] != null && node.nodeObjs[0].topicPrefab != null
            ? node.nodeObjs[0].topicPrefab
            : AssetDatabase.LoadAssetAtPath<GameObject>(introPath);
        GameObject topicPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(topicPath);
        if (introPrefab == null) throw new InvalidOperationException("缺少 00介绍视频 Prefab: " + introPath);
        if (topicPrefab == null) throw new InvalidOperationException("缺少题目 Prefab: " + topicPath);

        List<StepObjs> steps = new List<StepObjs>();
        for (int i = 0; i < buttons.Length; i++)
        {
            steps.Add(new StepObjs
            {
                stepIndex = i,
                stepObjs = new List<GameObject> { buttons[i] }
            });
        }

        node.nodeObjs = new List<TopicObjs>
        {
            new TopicObjs { topicPrefab = introPrefab, topicObjs = new List<StepObjs>() },
            new TopicObjs { topicPrefab = topicPrefab, topicObjs = steps }
        };
    }

    private static void ApplyAllowedModules(TexCore_HeadMenu headMenu)
    {
        SerializedObject so = new SerializedObject(headMenu);
        SerializedProperty prop = so.FindProperty("allowedModuleNames");
        if (prop == null) throw new InvalidOperationException("TexCore_HeadMenu 缺少 allowedModuleNames 字段。");
        prop.arraySize = AllowedModules.Length;
        for (int i = 0; i < AllowedModules.Length; i++)
        {
            prop.GetArrayElementAtIndex(i).stringValue = AllowedModules[i];
        }
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void CleanupKnowledge(KnowledgeManager knowledge)
    {
        if (knowledge.knowledges != null)
        {
            knowledge.knowledges.RemoveAll(n => n == null || n.name == "01服务器网络搭建" || n.name == "02软件系统安装");
        }
        if (knowledge.panelRoot == null && knowledge.transform.childCount > 0)
        {
            knowledge.panelRoot = knowledge.transform.GetChild(0).gameObject;
        }

        ClearTmpText(knowledge.headText);
        if (knowledge.trxtRoot != null)
        {
            ClearTmpText(knowledge.trxtRoot.GetComponent<TMP_Text>());
        }

        TexCore_UiPanelSanitizer.SanitizeHierarchy(knowledge.transform);
    }

    private static void ClearTmpText(TMP_Text text)
    {
        if (text == null)
        {
            return;
        }

        SerializedObject serialized = new SerializedObject(text);
        SerializedProperty textProperty = serialized.FindProperty("m_text");
        if (textProperty != null)
        {
            textProperty.stringValue = string.Empty;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        text.text = string.Empty;
        EditorUtility.SetDirty(text);
    }

    private static void BindKnowledgeCloseButton(KnowledgeManager knowledge)
    {
        Transform panelRoot = knowledge.panelRoot != null ? knowledge.panelRoot.transform : (knowledge.transform.childCount > 0 ? knowledge.transform.GetChild(0) : null);
        if (panelRoot == null) throw new InvalidOperationException("找不到知识库面板根节点。");
        PressableButton closeButton = panelRoot.GetComponentsInChildren<PressableButton>(true).FirstOrDefault(p => p.name == "Close Button");
        if (closeButton == null) throw new InvalidOperationException("找不到知识库 Close Button。");

        UnityEvent onClicked = closeButton.OnClicked;
        for (int i = onClicked.GetPersistentEventCount() - 1; i >= 0; i--)
        {
            UnityEventTools.RemovePersistentListener(onClicked, i);
        }
        UnityEventTools.AddVoidPersistentListener(onClicked, knowledge.ClosePanel);
        EditorUtility.SetDirty(closeButton);
    }

    private static void RegenerateConfig(Scene scene)
    {
        TexCore_ConfigManager manager = FindInScene<TexCore_ConfigManager>(scene);
        if (manager == null) throw new InvalidOperationException("03 场景缺少 TexCore_ConfigManager，无法生成 Config.xml。");

        string configPath = Path.Combine(Application.dataPath, "StreamingAssets", "Config.xml");
        ConfigleData config = XmlSerializer.LoadFromXml(configPath, typeof(ConfigleData)) as ConfigleData;
        if (config == null || config.datas == null)
        {
            throw new InvalidOperationException("无法读取 Config.xml 的 TexCore 配置根节点。");
        }

        manager.datas = config;
        manager.ReadDataFromPrefabSingle(config.datas, manager.prefabsPath);
        XmlSerializer.SaveToXml(configPath, config);
    }

    // ------------------------------------------------------------------ helpers

    private static string[] BuildTasks(string prefix, int count, string lastOverride)
    {
        string[] tasks = new string[count];
        for (int i = 0; i < count; i++)
        {
            tasks[i] = prefix + "_Step" + (i + 1).ToString("00") + "_下一步";
        }
        if (!string.IsNullOrEmpty(lastOverride) && count > 0) tasks[count - 1] = lastOverride;
        return tasks;
    }

    private static Scene EnsureSceneLoaded()
    {
        Scene scene = SceneManager.GetSceneByPath(ScenePath);
        if (!scene.IsValid() || !scene.isLoaded)
        {
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
        }
        return scene;
    }

    private static Transform FindCourseRoot(GameObject[] sceneRoots, string treeName)
    {
        foreach (GameObject root in sceneRoots)
        {
            if (root.name != treeName) continue;
            return root.transform.Find(CourseName);
        }
        return null;
    }

    private static void EnableModuleRoot(Transform courseRoot, string moduleName)
    {
        Transform module = courseRoot.Find(moduleName);
        if (module != null && !module.gameObject.activeSelf)
        {
            module.gameObject.SetActive(true);
            EditorUtility.SetDirty(module.gameObject);
        }
    }

    private static T FindInScene<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            T found = root.GetComponentInChildren<T>(true);
            if (found != null) return found;
        }
        return null;
    }

    private static void DeleteAssetIfExists(string assetPath)
    {
        if (AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(assetPath) != null)
        {
            AssetDatabase.DeleteAsset(assetPath);
        }
    }
}
