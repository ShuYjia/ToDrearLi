using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MixedReality.Toolkit;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Interaction.Toolkit;

public sealed class ButtonsCanvasHandMenuRuntimeTests
{
    private GameObject buttonsCanvas;
    private GameObject leftInteractorObject;
    private GameObject rightInteractorObject;
    private GameObject singleMenuCanvas;
    private GameObject backpackUi;

    [TearDown]
    public void TearDown()
    {
        UnityEngine.Object.DestroyImmediate(buttonsCanvas);
        UnityEngine.Object.DestroyImmediate(leftInteractorObject);
        UnityEngine.Object.DestroyImmediate(rightInteractorObject);
        UnityEngine.Object.DestroyImmediate(singleMenuCanvas);
        UnityEngine.Object.DestroyImmediate(backpackUi);
    }

    [Test]
    public void Configure_TracksOnlyTheLeftInteractorAndLeavesTheCanvasAtItsScenePose()
    {
        buttonsCanvas = new GameObject("Buttons Canvas", typeof(RectTransform), typeof(Canvas));
        leftInteractorObject = new GameObject("Left Interactor", typeof(XRRayInteractor));
        rightInteractorObject = new GameObject("Right Interactor", typeof(XRRayInteractor));

        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");

        Assert.That(runtimeType, Is.Not.Null);

        MethodInfo configureMethod = runtimeType.GetMethod(
            "Configure",
            BindingFlags.Public | BindingFlags.Static);

        Assert.That(configureMethod, Is.Not.Null);

        bool configured = (bool)configureMethod.Invoke(
            null,
            new object[]
            {
                buttonsCanvas,
                leftInteractorObject.GetComponent<XRRayInteractor>(),
                rightInteractorObject.GetComponent<XRRayInteractor>()
            });

        Assert.That(configured, Is.True);

        SolverHandler solverHandler = buttonsCanvas.GetComponent<SolverHandler>();
        HandConstraint handConstraint = buttonsCanvas.GetComponent<HandConstraint>();

        Assert.That(solverHandler, Is.Not.Null);
        Assert.That(handConstraint, Is.Not.Null);
        Assert.That(buttonsCanvas.GetComponent<HandBounds>(), Is.Not.Null);
        Assert.That(solverHandler.TrackedTargetType, Is.EqualTo(TrackedObjectType.Interactor));
        Assert.That(solverHandler.TrackedHandedness, Is.EqualTo(Handedness.Left));
        Assert.That(solverHandler.PreferredTrackedHandedness, Is.EqualTo(Handedness.Left));
        Assert.That(solverHandler.LeftInteractor, Is.SameAs(leftInteractorObject.GetComponent<XRRayInteractor>()));
        Assert.That(solverHandler.RightInteractor, Is.Null);
        Assert.That(solverHandler.UpdateSolvers, Is.False);
        Assert.That(solverHandler.AdditionalOffset, Is.EqualTo(Vector3.zero));
        Assert.That(handConstraint.HideHandCursorsOnActivate, Is.False);

        bool configuredAgain = (bool)configureMethod.Invoke(
            null,
            new object[]
            {
                buttonsCanvas,
                leftInteractorObject.GetComponent<XRRayInteractor>(),
                rightInteractorObject.GetComponent<XRRayInteractor>()
            });

        Assert.That(configuredAgain, Is.True);
        Assert.That(buttonsCanvas.GetComponents<SolverHandler>(), Has.Length.EqualTo(1));
        Assert.That(buttonsCanvas.GetComponents<HandConstraint>(), Has.Length.EqualTo(1));
    }

    [Test]
    public void Configure_UsesHandJointWhenControllerLookupIsUnavailable()
    {
        buttonsCanvas = new GameObject("Buttons Canvas", typeof(RectTransform), typeof(Canvas));

        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
        MethodInfo configureMethod = runtimeType.GetMethod(
            "Configure", BindingFlags.Public | BindingFlags.Static);
        bool configured = (bool)configureMethod.Invoke(
            null,
            new object[] { buttonsCanvas, null, null });

        SolverHandler solverHandler = buttonsCanvas.GetComponent<SolverHandler>();
        Assert.That(configured, Is.True);
        Assert.That(solverHandler, Is.Not.Null);
        Assert.That(solverHandler.TrackedTargetType, Is.EqualTo(TrackedObjectType.HandJoint));
        Assert.That(solverHandler.TrackedHandedness, Is.EqualTo(Handedness.Left));
    }

    [Test]
    public void LeftX_UsesAShortPressToToggleAndAHoldToFollowTheLeftHand()
    {
        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
        FieldInfo keyboardBindingField = runtimeType.GetField(
            "KeyboardXBinding",
            BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo longPressMethod = runtimeType.GetMethod(
            "IsLongPress",
            BindingFlags.Public | BindingFlags.Static);
        MethodInfo followMethod = runtimeType.GetMethod(
            "ShouldFollowLeftHand",
            BindingFlags.Public | BindingFlags.Static);

        Assert.That(keyboardBindingField, Is.Not.Null);
        Assert.That(keyboardBindingField.GetValue(null), Is.EqualTo("<Keyboard>/x"));
        Assert.That(longPressMethod, Is.Not.Null);
        Assert.That(followMethod, Is.Not.Null);
        Assert.That((bool)longPressMethod.Invoke(null, new object[] { 0.34f }), Is.False);
        Assert.That((bool)longPressMethod.Invoke(null, new object[] { 0.35f }), Is.True);
        Assert.That((bool)followMethod.Invoke(null, new object[] { false, 1f }), Is.False);
        Assert.That((bool)followMethod.Invoke(null, new object[] { true, 0.35f }), Is.True);
    }

    [Test]
    public void ButtonsSwitchAmongMutuallyExclusiveUiAndReturnToButtonsCanvas()
    {
        buttonsCanvas = new GameObject("Buttons Canvas");
        Transform listItems = new GameObject("ListItems").transform;
        listItems.SetParent(buttonsCanvas.transform, false);
        Transform parentObject = new GameObject("ParentObject").transform;
        parentObject.SetParent(listItems, false);

        GameObject singleMenuButtonObject = new GameObject("List Item");
        singleMenuButtonObject.transform.SetParent(parentObject, false);
        PressableButton singleMenuButton = singleMenuButtonObject.AddComponent<PressableButton>();

        GameObject backpackButtonObject = new GameObject("List Item (3)");
        backpackButtonObject.transform.SetParent(parentObject, false);
        PressableButton backpackButton = backpackButtonObject.AddComponent<PressableButton>();

        singleMenuCanvas = new GameObject("Single Menu Canvas");
        backpackUi = new GameObject("背包UI");

        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
        MethodInfo configureButtonsMethod = runtimeType.GetMethod(
            "ConfigureSceneButtonActions",
            BindingFlags.Public | BindingFlags.Static);

        Assert.That(configureButtonsMethod, Is.Not.Null);
        bool configured = (bool)configureButtonsMethod.Invoke(
            null,
            new object[] { buttonsCanvas, singleMenuCanvas, backpackUi });

        Assert.That(configured, Is.True);
        Assert.That(buttonsCanvas.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.False);

        singleMenuButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.False);
        Assert.That(singleMenuCanvas.activeSelf, Is.True);
        Assert.That(backpackUi.activeSelf, Is.False);

        backpackButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.False);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.True);

        MethodInfo showButtonsMethod = runtimeType.GetMethod(
            "ShowButtonsCanvas",
            BindingFlags.Public | BindingFlags.Static);
        Assert.That(showButtonsMethod, Is.Not.Null);
        showButtonsMethod.Invoke(
            null,
            new object[] { buttonsCanvas, singleMenuCanvas, backpackUi });

        Assert.That(buttonsCanvas.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.False);
    }

    [Test]
    public void ConfigureSceneButtonActions_HidesOtherUiWhenBackpackIsMissing()
    {
        buttonsCanvas = new GameObject("Buttons Canvas");
        Transform listItems = new GameObject("ListItems").transform;
        listItems.SetParent(buttonsCanvas.transform, false);
        Transform parentObject = new GameObject("ParentObject").transform;
        parentObject.SetParent(listItems, false);

        GameObject singleMenuButtonObject = new GameObject("List Item");
        singleMenuButtonObject.transform.SetParent(parentObject, false);
        PressableButton singleMenuButton = singleMenuButtonObject.AddComponent<PressableButton>();
        singleMenuCanvas = new GameObject("Single Menu Canvas");

        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
        MethodInfo configureButtonsMethod = runtimeType.GetMethod(
            "ConfigureSceneButtonActions",
            BindingFlags.Public | BindingFlags.Static);
        bool configured = (bool)configureButtonsMethod.Invoke(
            null,
            new object[] { buttonsCanvas, singleMenuCanvas, null });

        Assert.That(configured, Is.True);
        Assert.That(buttonsCanvas.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);

        singleMenuButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.False);
        Assert.That(singleMenuCanvas.activeSelf, Is.True);
    }

    [Test]
    public void LinkedUiPosesShareButtonsCanvasOriginAndRotation()
    {
        buttonsCanvas = new GameObject("Buttons Canvas", typeof(RectTransform), typeof(Canvas));
        singleMenuCanvas = new GameObject("Single Menu Canvas");
        backpackUi = new GameObject("背包UI");
        singleMenuCanvas.transform.position = new Vector3(10f, 10f, 10f);
        backpackUi.transform.position = new Vector3(-10f, -10f, -10f);

        Type runtimeType = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
        MethodInfo applyPoseMethod = runtimeType.GetMethod(
            "ApplyLinkedPose",
            BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[]
            {
                typeof(Transform),
                typeof(Transform),
                typeof(Vector3),
                typeof(Quaternion),
                typeof(Vector3)
            },
            null);
        FieldInfo singleOffsetField = runtimeType.GetField(
            "SingleMenuFollowOffset",
            BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo backpackOffsetField = runtimeType.GetField(
            "BackpackFollowOffset",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.That(applyPoseMethod, Is.Not.Null);
        Assert.That(singleOffsetField, Is.Not.Null);
        Assert.That(backpackOffsetField, Is.Not.Null);

        Transform source = buttonsCanvas.transform;
        Vector3 singleOffset = (Vector3)singleOffsetField.GetValue(null);
        Vector3 backpackOffset = (Vector3)backpackOffsetField.GetValue(null);
        source.position = new Vector3(2f, 3f, 4f);
        source.rotation = Quaternion.Euler(0f, 45f, 0f);

        applyPoseMethod.Invoke(
            null,
            new object[]
            {
                source,
                singleMenuCanvas.transform,
                Vector3.zero,
                Quaternion.identity,
                singleOffset
            });
        applyPoseMethod.Invoke(
            null,
            new object[]
            {
                source,
                backpackUi.transform,
                Vector3.zero,
                Quaternion.identity,
                backpackOffset
            });

        Assert.That(singleOffset, Is.EqualTo(Vector3.zero));
        Assert.That(backpackOffset, Is.EqualTo(Vector3.zero));
        Assert.That(singleMenuCanvas.transform.position, Is.EqualTo(source.position));
        Assert.That(backpackUi.transform.position, Is.EqualTo(source.position));
        Assert.That(singleMenuCanvas.transform.rotation, Is.EqualTo(source.rotation));
        Assert.That(backpackUi.transform.rotation, Is.EqualTo(source.rotation));
    }

    [Test]
    public void Scene03_HasButtonsCanvasBackpackEntryAndBackpackUi()
    {
        Scene previousScene = SceneManager.GetActiveScene();
        Scene scene = OpenScene03ForTest(out bool closeAfter);
        try
        {
            GameObject buttonsCanvasObject = FindRootObject(scene, "Buttons Canvas");
            Assert.That(buttonsCanvasObject, Is.Not.Null, "03 场景缺少 Buttons Canvas。");
            Assert.That(buttonsCanvasObject.GetComponent<Canvas>(), Is.Not.Null);
            Assert.That(FindRootObject(scene, "Single Menu Canvas"), Is.Not.Null, "03 场景缺少 Single Menu Canvas。");
            Assert.That(FindRootObject(scene, "背包UI"), Is.Not.Null, "03 场景缺少 背包UI。");
            Assert.That(FindSceneButton(buttonsCanvasObject, "List Item (3)"), Is.Not.Null,
                "03 场景缺少背包入口按钮 List Item (3)。");
        }
        finally
        {
            CloseScene03ForTest(scene, closeAfter, previousScene);
        }
    }

    [Test]
    public void Scene03_ButtonsSwitchToBackpackAndBackToMenu()
    {
        Scene previousScene = SceneManager.GetActiveScene();
        Scene scene = OpenScene03ForTest(out bool closeAfter);
        GameObject buttonsCanvasObject = null;
        GameObject singleMenuCanvasObject = null;
        GameObject backpackUiObject = null;
        Canvas buttonsCanvas = null;
        Canvas singleMenuCanvas = null;
        Canvas backpackUi = null;
        bool buttonsCanvasEnabled = true;
        bool singleMenuCanvasEnabled = true;
        bool backpackUiEnabled = true;
        List<KeyValuePair<PressableButton, bool>> buttonStates =
            new List<KeyValuePair<PressableButton, bool>>();
        try
        {
            buttonsCanvasObject = FindRootObject(scene, "Buttons Canvas");
            singleMenuCanvasObject = FindRootObject(scene, "Single Menu Canvas");
            backpackUiObject = FindRootObject(scene, "背包UI");
            Assert.That(buttonsCanvasObject, Is.Not.Null);
            Assert.That(singleMenuCanvasObject, Is.Not.Null);
            Assert.That(backpackUiObject, Is.Not.Null);

            buttonsCanvas = buttonsCanvasObject.GetComponent<Canvas>();
            singleMenuCanvas = singleMenuCanvasObject.GetComponent<Canvas>();
            backpackUi = backpackUiObject.GetComponent<Canvas>();
            Assert.That(buttonsCanvas, Is.Not.Null);
            Assert.That(singleMenuCanvas, Is.Not.Null);
            Assert.That(backpackUi, Is.Not.Null);

            buttonsCanvasEnabled = buttonsCanvas.enabled;
            singleMenuCanvasEnabled = singleMenuCanvas.enabled;
            backpackUiEnabled = backpackUi.enabled;
            RecordButtonStates(buttonsCanvasObject, buttonStates);
            RecordButtonStates(singleMenuCanvasObject, buttonStates);
            RecordButtonStates(backpackUiObject, buttonStates);

            PressableButton singleMenuButton = FindSceneButton(buttonsCanvasObject, "List Item");
            PressableButton backpackButton = FindSceneButton(buttonsCanvasObject, "List Item (3)");
            PressableButton backpackPanelButton = backpackUiObject.GetComponentInChildren<PressableButton>(true);
            Assert.That(singleMenuButton, Is.Not.Null);
            Assert.That(backpackButton, Is.Not.Null);
            Assert.That(backpackPanelButton, Is.Not.Null, "背包UI 应包含章节按钮用于验证可见性联动。");

            Type runtimeType = GetRuntimeType();
            MethodInfo configureButtonsMethod = runtimeType.GetMethod(
                "ConfigureSceneButtonActions",
                BindingFlags.Public | BindingFlags.Static);
            Assert.That(configureButtonsMethod, Is.Not.Null);
            bool configured = (bool)configureButtonsMethod.Invoke(
                null,
                new object[] { buttonsCanvasObject, singleMenuCanvasObject, backpackUiObject });
            Assert.That(configured, Is.True);

            Assert.That(buttonsCanvas.enabled, Is.True);
            Assert.That(singleMenuCanvas.enabled, Is.False);
            Assert.That(backpackUi.enabled, Is.False);
            Assert.That(singleMenuButton.enabled, Is.True);
            Assert.That(backpackButton.enabled, Is.True);
            Assert.That(backpackPanelButton.enabled, Is.False);

            backpackButton.OnClicked.Invoke();
            Assert.That(buttonsCanvas.enabled, Is.False);
            Assert.That(singleMenuCanvas.enabled, Is.False);
            Assert.That(backpackUi.enabled, Is.True);
            Assert.That(singleMenuButton.enabled, Is.False);
            Assert.That(backpackButton.enabled, Is.False);
            Assert.That(backpackPanelButton.enabled, Is.True);

            singleMenuButton.OnClicked.Invoke();
            Assert.That(buttonsCanvas.enabled, Is.False);
            Assert.That(singleMenuCanvas.enabled, Is.True);
            Assert.That(backpackUi.enabled, Is.False);
            Assert.That(backpackPanelButton.enabled, Is.False);

            MethodInfo showButtonsMethod = runtimeType.GetMethod(
                "ShowButtonsCanvas",
                BindingFlags.Public | BindingFlags.Static);
            Assert.That(showButtonsMethod, Is.Not.Null);
            showButtonsMethod.Invoke(
                null,
                new object[] { buttonsCanvasObject, singleMenuCanvasObject, backpackUiObject });

            Assert.That(buttonsCanvas.enabled, Is.True);
            Assert.That(singleMenuCanvas.enabled, Is.False);
            Assert.That(backpackUi.enabled, Is.False);
            Assert.That(singleMenuButton.enabled, Is.True);
            Assert.That(backpackButton.enabled, Is.True);
            Assert.That(backpackPanelButton.enabled, Is.False);
        }
        finally
        {
            Type runtimeType = GetRuntimeType();
            MethodInfo configureButtonsMethod = runtimeType.GetMethod(
                "ConfigureSceneButtonActions",
                BindingFlags.Public | BindingFlags.Static);
            if (configureButtonsMethod != null && buttonsCanvasObject != null)
            {
                configureButtonsMethod.Invoke(null, new object[] { buttonsCanvasObject, null, null });
            }

            RestoreButtonStates(buttonStates);
            if (buttonsCanvas != null)
            {
                buttonsCanvas.enabled = buttonsCanvasEnabled;
            }

            if (singleMenuCanvas != null)
            {
                singleMenuCanvas.enabled = singleMenuCanvasEnabled;
            }

            if (backpackUi != null)
            {
                backpackUi.enabled = backpackUiEnabled;
            }

            CloseScene03ForTest(scene, closeAfter, previousScene);
        }
    }

    [Test]
    public void ConfigureSceneButtonActions_RepeatedInitializationIsIdempotentAndRemovesStaleListeners()
    {
        CreateButtonRig(out PressableButton singleMenuButton, out PressableButton backpackButton);
        Type runtimeType = GetRuntimeType();
        MethodInfo configureButtonsMethod = runtimeType.GetMethod(
            "ConfigureSceneButtonActions",
            BindingFlags.Public | BindingFlags.Static);
        Assert.That(configureButtonsMethod, Is.Not.Null);

        configureButtonsMethod.Invoke(null, new object[] { buttonsCanvas, singleMenuCanvas, backpackUi });
        configureButtonsMethod.Invoke(null, new object[] { buttonsCanvas, singleMenuCanvas, backpackUi });

        Assert.That(buttonsCanvas.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.False);

        backpackButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.False);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.True);

        configureButtonsMethod.Invoke(null, new object[] { buttonsCanvas, null, backpackUi });
        Assert.That(buttonsCanvas.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.False);

        singleMenuButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.True,
            "重新配置后旧 Single Menu 监听必须被移除，点击不应切换。");
        Assert.That(singleMenuCanvas.activeSelf, Is.False);

        backpackButton.OnClicked.Invoke();
        Assert.That(buttonsCanvas.activeSelf, Is.False);
        Assert.That(backpackUi.activeSelf, Is.True);
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
    }

    [Test]
    public void ShowBackpackUi_WithNullBackpackKeepsButtonsCanvasVisible()
    {
        CreateButtonRig(out _, out _);
        Type runtimeType = GetRuntimeType();
        MethodInfo configureButtonsMethod = runtimeType.GetMethod(
            "ConfigureSceneButtonActions",
            BindingFlags.Public | BindingFlags.Static);
        MethodInfo showBackpackMethod = runtimeType.GetMethod(
            "ShowBackpackUi",
            BindingFlags.Public | BindingFlags.Static);
        Assert.That(configureButtonsMethod, Is.Not.Null);
        Assert.That(showBackpackMethod, Is.Not.Null);

        configureButtonsMethod.Invoke(null, new object[] { buttonsCanvas, singleMenuCanvas, null });
        showBackpackMethod.Invoke(null, new object[] { buttonsCanvas, singleMenuCanvas, null });

        Assert.That(buttonsCanvas.activeSelf, Is.True,
            "背包目标缺失时不能隐藏 Buttons Canvas，否则入口和背包会同时消失。");
        Assert.That(singleMenuCanvas.activeSelf, Is.False);
    }

    [Test]
    public void ResolveSceneObjects_Finds03ObjectsWhenAnotherSceneIsActive()
    {
        Scene previousScene = SceneManager.GetActiveScene();
        Scene scene03 = SceneManager.GetSceneByPath(TexCore_M02BackpackSceneSetup.ScenePath);
        bool closeScene03 = !scene03.IsValid() || !scene03.isLoaded;
        if (closeScene03)
        {
            scene03 = EditorSceneManager.OpenScene(
                TexCore_M02BackpackSceneSetup.ScenePath,
                OpenSceneMode.Additive);
        }

        Scene activeNonBusinessScene = previousScene;
        bool closeActiveNonBusinessScene = false;
        if (!activeNonBusinessScene.IsValid() ||
            !activeNonBusinessScene.isLoaded ||
            activeNonBusinessScene == scene03 ||
            activeNonBusinessScene.name == "03SingleplayerScene" ||
            activeNonBusinessScene.name == "00SingleplayerScene")
        {
            activeNonBusinessScene = SceneManager.GetSceneByPath("Assets/A_MRNet/Sence/01StartUp.unity");
            closeActiveNonBusinessScene = !activeNonBusinessScene.IsValid() ||
                !activeNonBusinessScene.isLoaded;
            if (closeActiveNonBusinessScene)
            {
                activeNonBusinessScene = EditorSceneManager.OpenScene(
                    "Assets/A_MRNet/Sence/01StartUp.unity",
                    OpenSceneMode.Additive);
            }
        }

        try
        {
            SceneManager.SetActiveScene(activeNonBusinessScene);
            Type runtimeType = GetRuntimeType();
            MethodInfo resolveMethod = runtimeType.GetMethod(
                "TryResolveSceneObjects",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(resolveMethod, Is.Not.Null);

            object[] arguments = { null, null, null };
            bool resolved = (bool)resolveMethod.Invoke(null, arguments);
            Assert.That(resolved, Is.True);

            Canvas resolvedButtons = (Canvas)arguments[0];
            GameObject resolvedSingleMenu = (GameObject)arguments[1];
            GameObject resolvedBackpack = (GameObject)arguments[2];
            Assert.That(resolvedButtons, Is.Not.Null);
            Assert.That(resolvedButtons.name, Is.EqualTo("Buttons Canvas"));
            Assert.That(resolvedButtons.gameObject.scene, Is.EqualTo(scene03));
            Assert.That(resolvedSingleMenu, Is.Not.Null);
            Assert.That(resolvedSingleMenu.scene, Is.EqualTo(scene03));
            Assert.That(resolvedBackpack, Is.Not.Null);
            Assert.That(resolvedBackpack.scene, Is.EqualTo(scene03));
        }
        finally
        {
            if (previousScene.IsValid() && previousScene.isLoaded)
            {
                SceneManager.SetActiveScene(previousScene);
            }

            if (closeActiveNonBusinessScene &&
                activeNonBusinessScene.IsValid() &&
                activeNonBusinessScene.isLoaded)
            {
                EditorSceneManager.CloseScene(activeNonBusinessScene, true);
            }

            if (closeScene03 && scene03.IsValid() && scene03.isLoaded)
            {
                EditorSceneManager.CloseScene(scene03, true);
            }
        }
    }

    private static Type GetRuntimeType()
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "Assembly-CSharp")
            .GetType("App.Runtime.HandMenu.ButtonsCanvasHandMenuRuntime");
    }

    private void CreateButtonRig(
        out PressableButton singleMenuButton,
        out PressableButton backpackButton)
    {
        buttonsCanvas = new GameObject("Buttons Canvas");
        Transform listItems = new GameObject("ListItems").transform;
        listItems.SetParent(buttonsCanvas.transform, false);
        Transform parentObject = new GameObject("ParentObject").transform;
        parentObject.SetParent(listItems, false);

        GameObject singleMenuButtonObject = new GameObject("List Item");
        singleMenuButtonObject.transform.SetParent(parentObject, false);
        singleMenuButton = singleMenuButtonObject.AddComponent<PressableButton>();

        GameObject backpackButtonObject = new GameObject("List Item (3)");
        backpackButtonObject.transform.SetParent(parentObject, false);
        backpackButton = backpackButtonObject.AddComponent<PressableButton>();

        singleMenuCanvas = new GameObject("Single Menu Canvas");
        backpackUi = new GameObject("背包UI");
    }

    private static Scene OpenScene03ForTest(out bool closeAfter)
    {
        Scene scene = SceneManager.GetSceneByPath(TexCore_M02BackpackSceneSetup.ScenePath);
        closeAfter = !scene.IsValid() || !scene.isLoaded;
        if (closeAfter)
        {
            scene = EditorSceneManager.OpenScene(
                TexCore_M02BackpackSceneSetup.ScenePath,
                OpenSceneMode.Additive);
        }

        return scene;
    }

    private static void CloseScene03ForTest(Scene scene, bool closeAfter, Scene previousScene)
    {
        if (previousScene.IsValid() && previousScene.isLoaded && previousScene != scene)
        {
            SceneManager.SetActiveScene(previousScene);
        }

        if (closeAfter && scene.IsValid() && scene.isLoaded)
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    private static GameObject FindRootObject(Scene scene, string objectName)
    {
        return scene.GetRootGameObjects()
            .FirstOrDefault(root => root != null && root.name == objectName);
    }

    private static PressableButton FindSceneButton(GameObject buttonsCanvas, string buttonName)
    {
        Transform parent = buttonsCanvas.transform.Find("ListItems/ParentObject");
        if (parent == null)
        {
            return null;
        }

        Transform button = parent.Find(buttonName);
        return button != null
            ? button.GetComponentInChildren<PressableButton>(true)
            : null;
    }

    private static void RecordButtonStates(
        GameObject root,
        List<KeyValuePair<PressableButton, bool>> states)
    {
        if (root == null)
        {
            return;
        }

        PressableButton[] buttons = root.GetComponentsInChildren<PressableButton>(true);
        for (int i = 0; i < buttons.Length; i++)
        {
            states.Add(new KeyValuePair<PressableButton, bool>(buttons[i], buttons[i].enabled));
        }
    }

    private static void RestoreButtonStates(List<KeyValuePair<PressableButton, bool>> states)
    {
        for (int i = 0; i < states.Count; i++)
        {
            if (states[i].Key != null)
            {
                states[i].Key.enabled = states[i].Value;
            }
        }
    }
}
