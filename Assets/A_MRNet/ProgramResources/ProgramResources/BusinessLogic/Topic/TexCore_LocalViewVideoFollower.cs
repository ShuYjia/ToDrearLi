using System;
using Bpf.Diagnostics;
using Bpf.Networking;
using UnityEngine;

/// <summary>
/// 多人房间视频面板的本地视野跟随器。
/// 只绑定本机 XR Rig 头部相机，把 World Space 面板固定在本地相机前方；
/// 本地相机暂不可用时隐藏面板并定时重试，离房/停用时清理跟随状态并隐藏面板。
/// </summary>
[DisallowMultipleComponent]
public sealed class TexCore_LocalViewVideoFollower : MonoBehaviour
{
    public const float FollowDistance = 1.2f;
    public const float DefaultRetryInterval = 0.2f;

    private const string LogTag = "tex_core_local_view_video_follower";

    private Canvas panelCanvas;
    private RectTransform panel;
    private float targetWorldWidth;
    private float targetWorldHeight;
    private float retryIntervalSeconds = DefaultRetryInterval;
    private Func<bool> sessionActiveProvider;
    private Func<Camera> localCameraProvider;
    private Camera boundCamera;
    private Vector3 matchedLocalScale = Vector3.one;
    private float nextRetryTime;
    private bool active;

    public void Begin(
        Canvas canvas,
        RectTransform panelRect,
        float worldWidth,
        float worldHeight,
        Func<bool> sessionProvider = null,
        Func<Camera> cameraProvider = null,
        float retryInterval = DefaultRetryInterval)
    {
        if (canvas == null || panelRect == null)
        {
            BpfLog.Warning(BpfLogCategory.Scene, LogTag,
                "本地视野跟随缺少 Canvas 或 RectTransform，跳过");
            active = false;
            return;
        }

        panelCanvas = canvas;
        panel = panelRect;
        targetWorldWidth = Mathf.Max(0f, worldWidth);
        targetWorldHeight = Mathf.Max(0f, worldHeight);
        sessionActiveProvider = sessionProvider ?? BpfCollaborationRequestApi.IsInSharedSession;
        localCameraProvider = cameraProvider ?? ResolveLocalXrCamera;
        retryIntervalSeconds = retryInterval;

        boundCamera = null;
        matchedLocalScale = Vector3.one;
        nextRetryTime = 0f;
        active = true;

        HidePanel();
        Tick();
    }

    public void StopAndHide()
    {
        active = false;
        boundCamera = null;
        HidePanel();
    }

    public void Tick()
    {
        if (!active || panelCanvas == null || panel == null)
        {
            return;
        }

        Func<bool> sessionProvider = sessionActiveProvider;
        if (sessionProvider == null || !sessionProvider())
        {
            StopAndHide();
            return;
        }

        if (boundCamera != null && !IsUsableLocalCamera(boundCamera))
        {
            boundCamera = null;
            HidePanel();
            nextRetryTime = Time.unscaledTime;
        }

        if (boundCamera == null)
        {
            if (Time.unscaledTime < nextRetryTime)
            {
                return;
            }

            nextRetryTime = Time.unscaledTime + Mathf.Max(0f, retryIntervalSeconds);
            Camera candidate = localCameraProvider != null ? localCameraProvider() : null;
            if (!IsUsableLocalCamera(candidate))
            {
                HidePanel();
                return;
            }

            BindCamera(candidate);
            return;
        }

        ApplyPose(boundCamera);
    }

    private void LateUpdate()
    {
        Tick();
    }

    private void OnDisable()
    {
        StopAndHide();
    }

    public static Camera ResolveLocalXrCamera()
    {
        BpfLocalRigPoseSource rig = BpfLocalRigPoseSource.Instance;
        if (rig == null)
        {
            return null;
        }

        Transform head = rig.Head;
        if (head == null)
        {
            return null;
        }

        Camera camera = head.GetComponent<Camera>();
        return IsUsableLocalCamera(camera) ? camera : null;
    }

    public static bool IsUsableLocalCamera(Camera camera)
    {
        if (camera == null || !camera.isActiveAndEnabled || !camera.gameObject.activeInHierarchy)
        {
            return false;
        }

        // 绝不绑定玩家头像上的相机（包括远端头像）。
        return camera.GetComponentInParent<BpfPlayerAvatar>() == null;
    }

    private void BindCamera(Camera camera)
    {
        boundCamera = camera;
        panelCanvas.worldCamera = camera;
        panelCanvas.enabled = true;

        panel.localScale = Vector3.one;
        ApplyPose(camera);
        Canvas.ForceUpdateCanvases();

        Vector3[] corners = new Vector3[4];
        panel.GetWorldCorners(corners);
        float width = Vector3.Distance(corners[0], corners[3]);
        float height = Vector3.Distance(corners[0], corners[1]);
        float scaleX = width > 0f ? targetWorldWidth / width : 1f;
        float scaleY = height > 0f ? targetWorldHeight / height : 1f;
        matchedLocalScale = new Vector3(scaleX, scaleY, Mathf.Min(scaleX, scaleY));

        panel.localScale = matchedLocalScale;
        ApplyPose(camera);
    }

    private void ApplyPose(Camera camera)
    {
        Transform cameraTransform = camera.transform;
        panel.rotation = cameraTransform.rotation;
        panel.position = cameraTransform.position + cameraTransform.forward * FollowDistance;
    }

    private void HidePanel()
    {
        if (panelCanvas == null)
        {
            return;
        }

        panelCanvas.enabled = false;
        panelCanvas.worldCamera = null;
    }
}
