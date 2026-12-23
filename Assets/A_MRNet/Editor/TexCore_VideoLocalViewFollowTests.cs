using System;
using System.Collections.Generic;
using System.Reflection;
using Bpf.Networking;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// 回归检查：多人房间视频面板只在生成时放到本地 XR 相机前方一次，
/// 之后保持固定世界位姿、不随视角移动或转向；相机缺失时隐藏等待重试，
/// 离房/停用时清理并隐藏面板，单机分支维持原摆放。
/// </summary>
public sealed class TexCore_VideoLocalViewFollowTests
{
    private readonly List<GameObject> created = new List<GameObject>();
    private BpfLocalRigPoseSource previousRigInstance;
    private bool rigInstanceOverridden;
    private BpfNetworkBootstrap previousBootstrapInstance;
    private bool bootstrapOverridden;

    [TearDown]
    public void TearDown()
    {
        if (rigInstanceOverridden)
        {
            SetStaticField(typeof(BpfLocalRigPoseSource), "instance", previousRigInstance);
            rigInstanceOverridden = false;
        }

        if (bootstrapOverridden)
        {
            SetStaticField(typeof(BpfNetworkBootstrap), "instance", previousBootstrapInstance);
            bootstrapOverridden = false;
        }

        for (int i = created.Count - 1; i >= 0; i--)
        {
            if (created[i] != null)
            {
                UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        created.Clear();
    }

    [Test]
    public void Follower_PlacesPanelInFrontOfLocalCamera_AndStaysFixedAfterMoveAndTurn()
    {
        Camera camera = CreateCamera(out _);
        Transform cameraTransform = camera.transform;
        cameraTransform.position = new Vector3(1.5f, 1.7f, -2.5f);
        cameraTransform.rotation = Quaternion.Euler(12f, 35f, -5f);

        Canvas canvas = CreatePanel(out RectTransform panel);
        TexCore_LocalViewVideoFollower follower =
            panel.gameObject.AddComponent<TexCore_LocalViewVideoFollower>();

        follower.Begin(canvas, panel, 1.0f, 0.6f, () => true, () => camera, 0f);

        Assert.That(canvas.enabled, Is.True);
        Assert.That(canvas.worldCamera, Is.SameAs(camera));
        AssertPanelInFrontOf(panel, cameraTransform);
        AssertWorldSize(panel, 1.0f, 0.6f);

        Vector3 placedPosition = panel.position;
        Quaternion placedRotation = panel.rotation;
        Vector3 matchedScale = panel.localScale;

        cameraTransform.position = new Vector3(-2f, 1.2f, 3f);
        cameraTransform.rotation = Quaternion.Euler(-20f, 120f, 8f);
        follower.Tick();

        Assert.That(Vector3.Distance(panel.position, placedPosition), Is.LessThan(1e-5f),
            "生成后不应随相机移动重新定位。");
        Assert.That(Quaternion.Angle(panel.rotation, placedRotation), Is.LessThan(0.01f),
            "生成后不应随相机转向改变朝向。");
        AssertWorldSize(panel, 1.0f, 0.6f);
        Assert.That(Vector3.Distance(panel.localScale, matchedScale), Is.LessThan(1e-4f),
            "面板尺寸不应在生成后漂移。");
        Assert.That(panel.gameObject.GetComponentsInChildren<Canvas>(true).Length, Is.EqualTo(1),
            "不应创建额外视频面板 Canvas。");
        Assert.That(UnityEngine.Object.FindObjectsOfType<TexCore_LocalViewVideoFollower>(true).Length,
            Is.EqualTo(1), "不应产生重复的跟随面板。");
    }

    [Test]
    public void Follower_StaysHiddenUntilCameraAvailable_AndPlacesOnlyOnce()
    {
        Canvas canvas = CreatePanel(out RectTransform panel);
        TexCore_LocalViewVideoFollower follower =
            panel.gameObject.AddComponent<TexCore_LocalViewVideoFollower>();

        Camera currentCamera = null;
        follower.Begin(canvas, panel, 1.0f, 0.6f, () => true, () => currentCamera, 0f);

        Assert.That(canvas.enabled, Is.False);
        Assert.That(canvas.worldCamera, Is.Null);

        Camera first = CreateCamera(out _);
        first.enabled = false;
        first.transform.position = new Vector3(0f, 1.6f, -3f);
        first.transform.rotation = Quaternion.Euler(5f, 20f, 0f);
        currentCamera = first;
        follower.Tick();

        Assert.That(canvas.enabled, Is.False);
        Assert.That(canvas.worldCamera, Is.Null);

        first.enabled = true;
        follower.Tick();

        Assert.That(canvas.enabled, Is.True);
        Assert.That(canvas.worldCamera, Is.SameAs(first));
        AssertPanelInFrontOf(panel, first.transform);

        Vector3 placedPosition = panel.position;
        Quaternion placedRotation = panel.rotation;

        first.transform.position = new Vector3(2f, 1.4f, 1f);
        first.transform.rotation = Quaternion.Euler(-15f, 75f, 0f);
        follower.Tick();

        Assert.That(Vector3.Distance(panel.position, placedPosition), Is.LessThan(1e-5f));
        Assert.That(Quaternion.Angle(panel.rotation, placedRotation), Is.LessThan(0.01f));

        // 生成后相机暂不可用不应隐藏或重新绑定到其他相机。
        first.gameObject.SetActive(false);
        follower.Tick();
        Assert.That(canvas.enabled, Is.True);
        Assert.That(canvas.worldCamera, Is.SameAs(first));
        Assert.That(Vector3.Distance(panel.position, placedPosition), Is.LessThan(1e-5f));
        Assert.That(Quaternion.Angle(panel.rotation, placedRotation), Is.LessThan(0.01f));

        Camera second = CreateCamera(out _);
        second.transform.position = new Vector3(3f, 1.5f, 2f);
        second.transform.rotation = Quaternion.Euler(0f, -60f, 0f);
        currentCamera = second;
        follower.Tick();

        Assert.That(canvas.enabled, Is.True);
        Assert.That(canvas.worldCamera, Is.SameAs(first));
        Assert.That(Vector3.Distance(panel.position, placedPosition), Is.LessThan(1e-5f));
        Assert.That(Quaternion.Angle(panel.rotation, placedRotation), Is.LessThan(0.01f));
    }

    [Test]
    public void Follower_StopsAndHides_WhenRoomInactiveOrComponentDisabled()
    {
        Camera camera = CreateCamera(out _);
        camera.transform.position = new Vector3(0f, 1.6f, -2f);
        Canvas canvas = CreatePanel(out RectTransform panel);
        TexCore_LocalViewVideoFollower follower =
            panel.gameObject.AddComponent<TexCore_LocalViewVideoFollower>();

        bool sessionActive = true;
        follower.Begin(canvas, panel, 1.0f, 0.6f, () => sessionActive, () => camera, 0f);
        Assert.That(canvas.enabled, Is.True);

        sessionActive = false;
        follower.Tick();

        Assert.That(canvas.enabled, Is.False);
        Assert.That(canvas.worldCamera, Is.Null);

        Vector3 stoppedPosition = panel.position;
        Quaternion stoppedRotation = panel.rotation;
        camera.transform.position = new Vector3(4f, 2f, 5f);
        camera.transform.rotation = Quaternion.Euler(30f, 90f, 0f);
        follower.Tick();

        Assert.That(Vector3.Distance(panel.position, stoppedPosition), Is.LessThan(1e-5f));
        Assert.That(Quaternion.Angle(panel.rotation, stoppedRotation), Is.LessThan(0.01f));

        sessionActive = true;
        follower.Begin(canvas, panel, 1.0f, 0.6f, () => sessionActive, () => camera, 0f);
        Assert.That(canvas.enabled, Is.True);

        MethodInfo onDisable = typeof(TexCore_LocalViewVideoFollower).GetMethod(
            "OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(onDisable, Is.Not.Null);
        onDisable.Invoke(follower, null);

        Assert.That(canvas.enabled, Is.False);
        Assert.DoesNotThrow(() => follower.StopAndHide());
        Assert.DoesNotThrow(() => follower.StopAndHide());
    }

    [Test]
    public void LocalCameraResolution_RejectsMissingRigAndNonLocalCameras()
    {
        OverrideRigInstance(null);

        Camera sceneMain = CreateCamera(out _);
        sceneMain.gameObject.tag = "MainCamera";
        sceneMain.enabled = true;
        Assert.That(Camera.main, Is.Not.Null, "测试前置：场景内应存在启用的 MainCamera。");
        Assert.That(TexCore_LocalViewVideoFollower.ResolveLocalXrCamera(), Is.Null,
            "无本地 Rig 时不得回退到场景主相机。");

        BpfLocalRigPoseSource rig = Track(new GameObject("RigSource")).AddComponent<BpfLocalRigPoseSource>();
        OverrideRigInstance(rig);
        SetPrivateField(rig, "head", null);
        Assert.That(TexCore_LocalViewVideoFollower.ResolveLocalXrCamera(), Is.Null,
            "本地 Rig 头部尚未解析时应返回空并等待重试。");

        SetPrivateField(rig, "head", sceneMain.transform);
        Assert.That(TexCore_LocalViewVideoFollower.ResolveLocalXrCamera(), Is.SameAs(sceneMain));

        Assert.That(TexCore_LocalViewVideoFollower.IsUsableLocalCamera(null), Is.False);
        Assert.That(TexCore_LocalViewVideoFollower.IsUsableLocalCamera(sceneMain), Is.True);

        sceneMain.enabled = false;
        Assert.That(TexCore_LocalViewVideoFollower.IsUsableLocalCamera(sceneMain), Is.False);
        Assert.That(TexCore_LocalViewVideoFollower.ResolveLocalXrCamera(), Is.Null);
    }

    [Test]
    public void OfflineDecision_DoesNotEnableLocalViewFollow()
    {
        FieldInfo bootstrapInstance = typeof(BpfNetworkBootstrap).GetField(
            "instance", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(bootstrapInstance, Is.Not.Null, "缺少 BpfNetworkBootstrap.instance");
        previousBootstrapInstance = (BpfNetworkBootstrap)bootstrapInstance.GetValue(null);
        bootstrapOverridden = true;
        bootstrapInstance.SetValue(null, null);

        Assert.That(BpfCollaborationRequestApi.IsInSharedSession(), Is.False);

        MethodInfo shouldFollow = typeof(TexCore_VideoTopic).GetMethod(
            "ShouldFollowLocalView", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(shouldFollow, Is.Not.Null, "缺少 TexCore_VideoTopic.ShouldFollowLocalView");
        Assert.That((bool)shouldFollow.Invoke(null, null), Is.False);
    }

    private Camera CreateCamera(out GameObject cameraObject)
    {
        cameraObject = Track(new GameObject("LocalCamera"));
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.enabled = true;
        return camera;
    }

    private Canvas CreatePanel(out RectTransform panel)
    {
        GameObject panelObject = Track(new GameObject(
            "VideoPanel", typeof(RectTransform), typeof(Canvas)));
        Canvas canvas = panelObject.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.enabled = true;

        panel = panelObject.GetComponent<RectTransform>();
        panel.anchorMin = new Vector2(0.5f, 0.5f);
        panel.anchorMax = new Vector2(0.5f, 0.5f);
        panel.sizeDelta = new Vector2(1196.86f, 666.27f);
        return canvas;
    }

    private GameObject Track(GameObject gameObject)
    {
        created.Add(gameObject);
        return gameObject;
    }

    private void OverrideRigInstance(BpfLocalRigPoseSource value)
    {
        FieldInfo field = typeof(BpfLocalRigPoseSource).GetField(
            "instance", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, "缺少 BpfLocalRigPoseSource.instance");
        if (!rigInstanceOverridden)
        {
            previousRigInstance = (BpfLocalRigPoseSource)field.GetValue(null);
            rigInstanceOverridden = true;
        }

        field.SetValue(null, value);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        FieldInfo field = target.GetType().GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, "缺少字段 " + fieldName);
        field.SetValue(target, value);
    }

    private static void SetStaticField(Type type, string fieldName, object value)
    {
        FieldInfo field = type.GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, "缺少字段 " + type.Name + "." + fieldName);
        field.SetValue(null, value);
    }

    private static void AssertPanelInFrontOf(RectTransform panel, Transform cameraTransform)
    {
        Vector3 expectedPosition =
            cameraTransform.position + cameraTransform.forward * TexCore_LocalViewVideoFollower.FollowDistance;
        Assert.That(Vector3.Distance(panel.position, expectedPosition), Is.LessThan(1e-3f),
            "面板应位于本地相机前方固定距离。");
        Assert.That(Quaternion.Angle(panel.rotation, cameraTransform.rotation), Is.LessThan(0.1f),
            "面板朝向应与本地相机一致。");
    }

    private static void AssertWorldSize(RectTransform panel, float expectedWidth, float expectedHeight)
    {
        Vector3[] corners = new Vector3[4];
        panel.GetWorldCorners(corners);
        Assert.That(Vector3.Distance(corners[0], corners[3]), Is.EqualTo(expectedWidth).Within(0.01f),
            "面板世界宽度应匹配旧锚点可读尺寸。");
        Assert.That(Vector3.Distance(corners[0], corners[1]), Is.EqualTo(expectedHeight).Within(0.01f),
            "面板世界高度应匹配旧锚点可读尺寸。");
    }
}
