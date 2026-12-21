using System.Collections.Generic;
using TMPro;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 远端玩家头像（Host 通过 SpawnWithOwnership 生成，所有权归对应客户端）。
    ///
    /// 可视化：头（球体）+ 左手/右手（小立方体）+ 头顶名牌（世界空间 TMP）。
    /// 阶段 1 全部运行期生成，不依赖预制体里的子节点；
    /// 头/手 Transform 由 <see cref="BpfPlayerPoseSync"/> 驱动。
    ///
    /// 自己的头像（IsOwner）贴在本人 Rig 上；他人头像走网络插值。
    /// </summary>
    [DisallowMultipleComponent]
    public class BpfPlayerAvatar : NetworkBehaviour
    {
        private readonly NetworkVariable<FixedString32Bytes> playerName =
            new NetworkVariable<FixedString32Bytes>(
                new FixedString32Bytes("玩家"),
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server);

        /// <summary>按 ClientId 索引的在线头像表（各端本地视图，主线程使用）。</summary>
        public static readonly Dictionary<ulong, BpfPlayerAvatar> Active = new Dictionary<ulong, BpfPlayerAvatar>();

        private Transform headVisual;
        private Transform leftVisual;
        private Transform rightVisual;
        private Transform nameplate;
        private TextMeshPro nameplateText;
        private BpfPlayerPoseSync poseSync;
        private bool visualsVisible = true;

        public string Nickname => playerName.Value.ToString();

        public Color32 Color => BpfPlayerPalette.GetColor((int)OwnerClientId);

        public BpfPlayerPoseSync PoseSync => poseSync;

        public override void OnNetworkSpawn()
        {
            Active[OwnerClientId] = this;
            BpfPlayerRegistry.Register(OwnerClientId, this);

            playerName.OnValueChanged += HandleNameChanged;

            poseSync = GetComponent<BpfPlayerPoseSync>();
            if (poseSync == null)
            {
                poseSync = gameObject.AddComponent<BpfPlayerPoseSync>();
            }

            EnsureVisuals();
            poseSync.BindVisuals(headVisual, leftVisual, rightVisual);
            RefreshVisualVisibility();

            BpfNetLog.Info("Bpf|Avatar", "spawned",
                "玩家头像已同步：clientId=" + OwnerClientId + " 昵称=" + Nickname
                + " isOwner=" + IsOwner);
        }

        public override void OnNetworkDespawn()
        {
            playerName.OnValueChanged -= HandleNameChanged;
            if (Active.TryGetValue(OwnerClientId, out BpfPlayerAvatar self) && self == this)
            {
                Active.Remove(OwnerClientId);
            }

            BpfPlayerRegistry.Unregister(OwnerClientId, this);
        }

        /// <summary>Host 专用：写入审批阶段登记的昵称。</summary>
        public void ApplyProfile(BpfConnectionProfile profile)
        {
            if (!IsServer)
            {
                return;
            }

            playerName.Value = new FixedString32Bytes(profile.playerName);
        }

        // ------------------------------------------------------------ 可视化

        /// <summary>运行期生成头/手/名牌（预制体留空时自建，均挂到本头像下随之销毁）。</summary>
        private void EnsureVisuals()
        {
            if (headVisual == null)
            {
                headVisual = CreateVisual("HeadVisual", PrimitiveType.Sphere, 0.16f, Color);
                headVisual.SetParent(transform, true);
            }

            if (leftVisual == null)
            {
                leftVisual = CreateVisual("LeftHandVisual", PrimitiveType.Cube, 0.07f, Color);
                leftVisual.SetParent(transform, true);
            }

            if (rightVisual == null)
            {
                rightVisual = CreateVisual("RightHandVisual", PrimitiveType.Cube, 0.07f, Color);
                rightVisual.SetParent(transform, true);
            }

            if (nameplate == null)
            {
                nameplate = CreateNameplate(Nickname, Color);
                if (nameplate != null)
                {
                    nameplate.SetParent(transform, true);
                    nameplateText = nameplate.GetComponentInChildren<TextMeshPro>();
                }
            }
        }

        private static Transform CreateVisual(string name, PrimitiveType type, float size, Color32 color)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            Collider collider = go.GetComponent<Collider>();
            if (collider != null)
            {
                // 可视化副本不参与物理
                Object.Destroy(collider);
            }

            go.transform.localScale = Vector3.one * size;
            Renderer renderer = go.GetComponent<Renderer>();
            if (renderer != null)
            {
                // URP 工程里 Standard 不存在，按管线逐级回退
                Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                                ?? Shader.Find("Standard")
                                ?? Shader.Find("Sprites/Default");
                if (shader != null)
                {
                    renderer.material = new Material(shader);
                    renderer.material.color = color;
                }
            }

            return go.transform;
        }

        private static Transform CreateNameplate(string nickname, Color32 color)
        {
            GameObject go = new GameObject("Nameplate");
            TextMeshPro text = go.AddComponent<TextMeshPro>();
            text.text = string.IsNullOrEmpty(nickname) ? "玩家" : nickname;
            text.fontSize = 4f;
            text.alignment = TextAlignmentOptions.Center;
            text.color = color;

            // 默认字体 LiberationSans SDF 不含中日韩字形，直接用会把“玩家”
            // 渲染成方块（日志里是 U+25A1 替换告警）。优先挑场景里已加载的
            // 中文字体，再退回 TMP 的 fallback 列表。
            TMP_FontAsset font = ResolveCjkFont();
            if (font != null)
            {
                text.font = font;
            }

            // 世界空间文本：默认 1 单位=1 米太大，缩到挂牌尺度
            go.transform.localScale = new Vector3(0.02f, 0.02f, 0.02f);
            return go.transform;
        }

        /// <summary>
        /// 找一个能显示中文的 TMP 字体。名牌是运行期对象，拿不到大厅面板的
        /// 缓存，所以这里按“场景已用字体 → TMP fallback → 默认字体”顺序找。
        ///
        /// 检测字符必须与 BpfLanLobbyPanel.ResolveCjkFont 保持一致，用“协”“校”。
        /// 早期这里检测“玩”“家”：SIMHEI SDF 是 Dynamic 字体，“玩”不在预生成
        /// 字符表里，HasCharacter 默认不尝试补字会返回 false，于是跳过 SIMHEI
        /// 退回 LiberationSans，名牌上的中文全部渲染成方框。
        /// </summary>
        private static TMP_FontAsset ResolveCjkFont()
        {
            foreach (TextMeshProUGUI candidate in UnityEngine.Object.FindObjectsOfType<TextMeshProUGUI>(true))
            {
                TMP_FontAsset font = candidate != null ? candidate.font : null;
                if (font != null && font.HasCharacter('协') && font.HasCharacter('校'))
                {
                    return font;
                }
            }

            if (TMP_Settings.fallbackFontAssets != null)
            {
                foreach (TMP_FontAsset fallback in TMP_Settings.fallbackFontAssets)
                {
                    if (fallback != null && fallback.HasCharacter('协') && fallback.HasCharacter('校'))
                    {
                        return fallback;
                    }
                }
            }

            return TMP_Settings.defaultFontAsset;
        }

        private static bool ShouldShowVisuals(bool isOwner, BpfSessionPhase phase)
        {
            // 本机自己的头像仅在校准阶段显示左手/右手方块，校准完成进入 Playing 后隐藏；
            // 远端玩家头像始终可见。
            return !isOwner || phase == BpfSessionPhase.Calibrating;
        }

        private void RefreshVisualVisibility()
        {
            if (!IsSpawned)
            {
                return;
            }

            if (headVisual == null && leftVisual == null && rightVisual == null && nameplate == null)
            {
                return;
            }

            BpfSessionPhase phase = BpfSessionState.Instance != null
                ? BpfSessionState.Instance.Phase
                : BpfSessionPhase.Offline;
            SetVisualsVisible(ShouldShowVisuals(IsOwner, phase));
        }

        private void SetVisualsVisible(bool visible)
        {
            if (visualsVisible == visible)
            {
                return;
            }

            visualsVisible = visible;
            if (headVisual != null)
            {
                headVisual.gameObject.SetActive(visible);
            }

            if (leftVisual != null)
            {
                leftVisual.gameObject.SetActive(visible);
            }

            if (rightVisual != null)
            {
                rightVisual.gameObject.SetActive(visible);
            }

            if (nameplate != null)
            {
                nameplate.gameObject.SetActive(visible);
            }
        }

        private void Update()
        {
            RefreshVisualVisibility();

            // 名牌跟随头顶并面向相机
            if (nameplate != null && headVisual != null)
            {
                nameplate.position = headVisual.position + Vector3.up * 0.25f;
                Camera cam = Camera.main;
                if (cam != null)
                {
                    nameplate.forward = cam.transform.forward;
                }
            }
        }

        private void HandleNameChanged(FixedString32Bytes previous, FixedString32Bytes current)
        {
            if (nameplateText != null)
            {
                nameplateText.text = current.ToString();
            }

            BpfNetLog.Info("Bpf|Avatar", "name_synced", "clientId=" + OwnerClientId + " 昵称=" + current);
        }
    }
}
