using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace MRAdaptiveTraining
{
    public sealed class M02TrainingResultView
    {
        public string stateText;
        public string actionText;
        public string reasonText;
        public string attemptText;
        public string unsavedWarning;
        public string actionError;
        public string teacherStatus;
        public string policyNotice;
        public bool canRetrySave;
        public bool canApplyDecision;
        public string applyButtonLabel;
    }

    /// <summary>
    /// M02 自适应训练的 PICO 世界空间 uGUI 面板（运行期构建，自带画布与
    /// TrackedDeviceGraphicRaycaster）：学生编号开始页、训练结果页、本机记录页。
    /// 不参与步骤裁决，所有状态来自 M02AdaptiveTrainingAdapter / 控制器。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class M02TrainingPanel : MonoBehaviour
    {
        private const float CanvasWidth = 900f;
        private const float CanvasHeight = 690f;
        private const float CanvasWorldScale = 0.0012f;
        private const float FollowDistance = 1.25f;
        private const float FollowHeight = -0.1f;
        private const float FollowSpeed = 4f;

        // Layout helpers reuse the existing BpfLanLobbyPanel conventions.
        private const float RowHeight = 44f;
        private const float ButtonHeight = 52f;
        private const float LabelFontSize = 22f;
        private const float SmallFontSize = 19f;

        public Action<string> onStartRequested;
        public Action onRetrySave;
        public Action onApplyDecision;
        public Action onOpenRecords;
        public Action onCloseRecords;
        public Action onRefreshRecords;
        public Action onExportCsv;

        private static TMP_FontAsset cjkFont;

        private Canvas canvas;
        private TrackedDeviceGraphicRaycaster raycaster;
        private RectTransform canvasRect;
        private GameObject startPanel;
        private GameObject resultPanel;
        private GameObject recordsPanel;
        private TMP_InputField studentInput;
        private TextMeshProUGUI startErrorText;
        private TextMeshProUGUI resultStateText;
        private TextMeshProUGUI resultActionText;
        private TextMeshProUGUI resultDetailText;
        private TextMeshProUGUI resultUnsavedText;
        private TextMeshProUGUI resultErrorText;
        private TextMeshProUGUI resultTeacherText;
        private TextMeshProUGUI resultNoticeText;
        private Button retrySaveButton;
        private Button applyDecisionButton;
        private TextMeshProUGUI applyDecisionLabel;
        private Button openRecordsButton;
        private Button exportButton;
        private TextMeshProUGUI recordsSummaryText;
        private TextMeshProUGUI recordsListText;
        private TextMeshProUGUI recordsMessageText;
        private RectTransform recordsViewport;
        private RectTransform recordsContent;
        private ScrollRect recordsScroll;

        public static M02TrainingPanel Create(Transform parent)
        {
            GameObject root = new GameObject("M02TrainingCanvas", typeof(RectTransform));
            root.transform.SetParent(parent, false);
            M02TrainingPanel panel = root.AddComponent<M02TrainingPanel>();
            panel.Build();
            return panel;
        }

        private void Build()
        {
            canvasRect = (RectTransform)transform;
            canvasRect.sizeDelta = new Vector2(CanvasWidth, CanvasHeight);
            transform.localScale = Vector3.one * CanvasWorldScale;

            canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 200;
            raycaster = gameObject.AddComponent<TrackedDeviceGraphicRaycaster>();

            Image background = gameObject.AddComponent<Image>();
            background.color = new Color(0.06f, 0.07f, 0.10f, 0.94f);
            background.raycastTarget = false;

            if (Application.platform == RuntimePlatform.Android &&
                FindObjectOfType<TexCore_AndroidTouchScreenKeyboardBridge>() == null)
            {
                gameObject.AddComponent<TexCore_AndroidTouchScreenKeyboardBridge>();
            }

            startPanel = BuildStartPanel();
            resultPanel = BuildResultPanel();
            recordsPanel = BuildRecordsPanel();
            startPanel.SetActive(false);
            resultPanel.SetActive(false);
            recordsPanel.SetActive(false);
            ApplyUiLayer(gameObject);
            SetCanvasVisible(false);
        }

        private GameObject BuildStartPanel()
        {
            GameObject panel = CreatePanelRoot("开始训练面板");
            TextMeshProUGUI title = CreateLabel("标题", panel.transform,
                "M02 服务器系统安装 · 自适应训练", 30f, TextAlignmentOptions.Center, Color.white);
            AddMinHeight(title.gameObject, 46f);
            TextMeshProUGUI description = CreateLabel("说明", panel.transform,
                "开始前请输入学生编号。训练记录仅保存在本机，不上传服务器；训练单位为完整 M02 流程。",
                SmallFontSize, TextAlignmentOptions.Left, new Color(0.8f, 0.86f, 0.95f));
            description.enableWordWrapping = true;
            AddMinHeight(description.gameObject, 54f);

            GameObject row = CreateRow("学生编号行", panel.transform);
            TextMeshProUGUI label = CreateLabel("标签", row.transform, "学生编号", LabelFontSize,
                TextAlignmentOptions.Left, new Color(0.85f, 0.9f, 0.95f));
            label.enableWordWrapping = false;
            LayoutElement labelLayout = label.gameObject.AddComponent<LayoutElement>();
            labelLayout.preferredWidth = 130f;
            labelLayout.minHeight = RowHeight;

            studentInput = CreateInputField("学生编号输入", row.transform, string.Empty, "请输入学生编号");
            LayoutElement inputLayout = studentInput.gameObject.AddComponent<LayoutElement>();
            inputLayout.flexibleWidth = 1f;
            inputLayout.minHeight = RowHeight;
            studentInput.onSubmit.AddListener(HandleStartSubmit);

            startErrorText = CreateLabel("校验提示", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(1f, 0.5f, 0.45f));
            startErrorText.enableWordWrapping = true;
            AddMinHeight(startErrorText.gameObject, 28f);

            Button startButton = CreateButton(panel.transform, "开始训练");
            startButton.onClick.AddListener(HandleStartClicked);

            TextMeshProUGUI notice = CreateLabel("规则说明", panel.transform, string.Empty,
                SmallFontSize, TextAlignmentOptions.Left, new Color(0.92f, 0.8f, 0.45f));
            notice.enableWordWrapping = true;
            AddMinHeight(notice.gameObject, 56f);
            notice.gameObject.name = "规则说明";
            // Store notice reference via name lookup when needed.
            return panel;
        }

        private GameObject BuildResultPanel()
        {
            GameObject panel = CreatePanelRoot("训练结果面板");
            TextMeshProUGUI title = CreateLabel("标题", panel.transform, "训练结果", 30f,
                TextAlignmentOptions.Center, Color.white);
            AddMinHeight(title.gameObject, 44f);

            resultStateText = CreateLabel("学习状态", panel.transform, string.Empty, 26f,
                TextAlignmentOptions.Left, new Color(0.85f, 0.95f, 1f));
            AddMinHeight(resultStateText.gameObject, 36f);

            resultActionText = CreateLabel("训练安排", panel.transform, string.Empty, 24f,
                TextAlignmentOptions.Left, new Color(0.75f, 0.95f, 0.75f));
            AddMinHeight(resultActionText.gameObject, 34f);

            resultDetailText = CreateLabel("尝试信息", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(0.82f, 0.85f, 0.9f));
            resultDetailText.enableWordWrapping = true;
            AddMinHeight(resultDetailText.gameObject, 30f);

            resultUnsavedText = CreateLabel("保存失败提示", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(1f, 0.55f, 0.45f));
            resultUnsavedText.enableWordWrapping = true;
            AddMinHeight(resultUnsavedText.gameObject, 28f);

            resultErrorText = CreateLabel("执行提示", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(1f, 0.55f, 0.45f));
            resultErrorText.enableWordWrapping = true;
            AddMinHeight(resultErrorText.gameObject, 28f);

            resultTeacherText = CreateLabel("教师处理状态", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(1f, 0.82f, 0.4f));
            resultTeacherText.enableWordWrapping = true;
            AddMinHeight(resultTeacherText.gameObject, 28f);

            GameObject actionRow = CreateRow("结果动作行", panel.transform);
            retrySaveButton = CreateButton(actionRow.transform, "重试保存");
            retrySaveButton.onClick.AddListener(() => onRetrySave?.Invoke());
            applyDecisionButton = CreateButton(actionRow.transform, "执行安排");
            applyDecisionLabel = applyDecisionButton.GetComponentInChildren<TextMeshProUGUI>();
            applyDecisionButton.onClick.AddListener(() => onApplyDecision?.Invoke());

            GameObject secondaryRow = CreateRow("记录动作行", panel.transform);
            openRecordsButton = CreateButton(secondaryRow.transform, "查看本机记录");
            openRecordsButton.onClick.AddListener(() => onOpenRecords?.Invoke());
            exportButton = CreateButton(secondaryRow.transform, "导出 CSV");
            exportButton.onClick.AddListener(() => onExportCsv?.Invoke());

            resultNoticeText = CreateLabel("规则说明", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(0.92f, 0.8f, 0.45f));
            resultNoticeText.enableWordWrapping = true;
            AddMinHeight(resultNoticeText.gameObject, 56f);
            return panel;
        }

        private GameObject BuildRecordsPanel()
        {
            GameObject panel = CreatePanelRoot("本机记录面板");
            TextMeshProUGUI title = CreateLabel("标题", panel.transform, "本机训练记录", 30f,
                TextAlignmentOptions.Center, Color.white);
            AddMinHeight(title.gameObject, 44f);

            recordsSummaryText = CreateLabel("记录概要", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(0.82f, 0.88f, 0.95f));
            recordsSummaryText.enableWordWrapping = true;
            AddMinHeight(recordsSummaryText.gameObject, 52f);

            GameObject scrollGo = new GameObject("记录滚动区", typeof(RectTransform));
            scrollGo.transform.SetParent(panel.transform, false);
            Image scrollImage = scrollGo.AddComponent<Image>();
            scrollImage.color = new Color(0.1f, 0.12f, 0.16f, 1f);
            LayoutElement scrollLayout = scrollGo.AddComponent<LayoutElement>();
            scrollLayout.minHeight = 350f;
            scrollLayout.flexibleHeight = 1f;

            GameObject viewport = new GameObject("Viewport", typeof(RectTransform));
            viewport.transform.SetParent(scrollGo.transform, false);
            Image viewportImage = viewport.AddComponent<Image>();
            viewportImage.color = new Color(0f, 0f, 0f, 0.01f);
            viewport.AddComponent<RectMask2D>();
            recordsViewport = (RectTransform)viewport.transform;
            recordsViewport.anchorMin = Vector2.zero;
            recordsViewport.anchorMax = Vector2.one;
            recordsViewport.offsetMin = new Vector2(8f, 8f);
            recordsViewport.offsetMax = new Vector2(-8f, -8f);

            GameObject content = new GameObject("Content", typeof(RectTransform));
            content.transform.SetParent(viewport.transform, false);
            recordsContent = (RectTransform)content.transform;
            recordsContent.anchorMin = new Vector2(0f, 1f);
            recordsContent.anchorMax = new Vector2(1f, 1f);
            recordsContent.pivot = new Vector2(0.5f, 1f);
            recordsContent.offsetMin = Vector2.zero;
            recordsContent.offsetMax = Vector2.zero;
            VerticalLayoutGroup contentLayout = content.AddComponent<VerticalLayoutGroup>();
            contentLayout.childControlWidth = true;
            contentLayout.childControlHeight = true;
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = false;
            contentLayout.spacing = 4f;
            ContentSizeFitter contentFitter = content.AddComponent<ContentSizeFitter>();
            contentFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            recordsListText = CreateLabel("记录列表", content.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.TopLeft, Color.white);
            recordsListText.enableWordWrapping = true;
            LayoutElement textLayout = recordsListText.gameObject.AddComponent<LayoutElement>();
            textLayout.flexibleWidth = 1f;

            recordsScroll = scrollGo.AddComponent<ScrollRect>();
            recordsScroll.horizontal = false;
            recordsScroll.vertical = true;
            recordsScroll.movementType = ScrollRect.MovementType.Clamped;
            recordsScroll.viewport = recordsViewport;
            recordsScroll.content = recordsContent;

            recordsMessageText = CreateLabel("导出提示", panel.transform, string.Empty, SmallFontSize,
                TextAlignmentOptions.Left, new Color(0.85f, 0.9f, 0.95f));
            recordsMessageText.enableWordWrapping = true;
            AddMinHeight(recordsMessageText.gameObject, 44f);

            GameObject row = CreateRow("记录按钮行", panel.transform);
            Button refreshButton = CreateButton(row.transform, "刷新记录");
            refreshButton.onClick.AddListener(() => onRefreshRecords?.Invoke());
            Button exportRecordsButton = CreateButton(row.transform, "导出 CSV");
            exportRecordsButton.onClick.AddListener(() => onExportCsv?.Invoke());
            Button backButton = CreateButton(row.transform, "返回结果");
            backButton.onClick.AddListener(() => onCloseRecords?.Invoke());
            return panel;
        }

        public void ShowStart(string studentIdDraft, string errorMessage, string policyNotice)
        {
            SetCanvasVisible(true);
            SetActivePanel(startPanel);
            if (studentInput != null)
            {
                string draft = studentIdDraft ?? string.Empty;
                if (studentInput.text != draft) studentInput.text = draft;
            }

            if (startErrorText != null)
            {
                startErrorText.text = errorMessage ?? string.Empty;
                startErrorText.color = string.IsNullOrEmpty(errorMessage)
                    ? new Color(1f, 0.5f, 0.45f)
                    : new Color(1f, 0.45f, 0.4f);
            }

            TextMeshProUGUI notice = FindLabel(startPanel.transform, "规则说明");
            if (notice != null) notice.text = policyNotice ?? string.Empty;
            PlaceInFrontOfUser(true);
        }

        public void ShowResult(M02TrainingResultView view)
        {
            if (view == null) return;
            SetCanvasVisible(true);
            SetActivePanel(resultPanel);
            if (resultStateText != null) resultStateText.text = "学习状态：" + (view.stateText ?? string.Empty);
            if (resultActionText != null) resultActionText.text = "训练安排：" + (view.actionText ?? string.Empty);
            if (resultDetailText != null) resultDetailText.text = view.reasonText ?? string.Empty;
            if (resultUnsavedText != null)
            {
                resultUnsavedText.text = view.unsavedWarning ?? string.Empty;
                resultUnsavedText.gameObject.SetActive(!string.IsNullOrEmpty(view.unsavedWarning));
            }

            if (resultErrorText != null)
            {
                resultErrorText.text = view.actionError ?? string.Empty;
                resultErrorText.gameObject.SetActive(!string.IsNullOrEmpty(view.actionError));
            }

            if (resultTeacherText != null)
            {
                resultTeacherText.text = view.teacherStatus ?? string.Empty;
                resultTeacherText.gameObject.SetActive(!string.IsNullOrEmpty(view.teacherStatus));
            }

            if (applyDecisionLabel != null)
            {
                applyDecisionLabel.text = string.IsNullOrEmpty(view.applyButtonLabel)
                    ? "执行安排"
                    : view.applyButtonLabel;
            }

            if (applyDecisionButton != null) applyDecisionButton.interactable = view.canApplyDecision;
            if (retrySaveButton != null)
            {
                retrySaveButton.gameObject.SetActive(view.canRetrySave);
                retrySaveButton.interactable = view.canRetrySave;
            }

            if (resultNoticeText != null) resultNoticeText.text = view.policyNotice ?? string.Empty;
            PlaceInFrontOfUser(true);
        }

        public void ShowRecords(List<AttemptRecord> records, int invalidCount, string directory,
            string exportMessage)
        {
            SetCanvasVisible(true);
            SetActivePanel(recordsPanel);
            if (recordsSummaryText != null)
            {
                string summary = "记录目录：" + (directory ?? string.Empty) + "\n共 " +
                    (records != null ? records.Count : 0) + " 条本机记录";
                if (invalidCount > 0)
                {
                    summary += "；发现 " + invalidCount + " 个无法读取的文件，未纳入统计";
                }

                recordsSummaryText.text = summary;
            }

            if (recordsListText != null) recordsListText.text = BuildRecordsText(records);
            if (recordsMessageText != null)
            {
                recordsMessageText.text = exportMessage ?? string.Empty;
                recordsMessageText.gameObject.SetActive(!string.IsNullOrEmpty(exportMessage));
            }

            if (recordsContent != null) LayoutRebuilder.ForceRebuildLayoutImmediate(recordsContent);
            if (recordsScroll != null) recordsScroll.verticalNormalizedPosition = 1f;
            PlaceInFrontOfUser(true);
        }

        public void HideAll()
        {
            startPanel.SetActive(false);
            resultPanel.SetActive(false);
            recordsPanel.SetActive(false);
            SetCanvasVisible(false);
        }

        public void SetRecordsMessage(string message)
        {
            if (recordsMessageText == null) return;
            recordsMessageText.text = message ?? string.Empty;
            recordsMessageText.gameObject.SetActive(!string.IsNullOrEmpty(message));
        }

        private static string BuildRecordsText(List<AttemptRecord> records)
        {
            if (records == null || records.Count == 0) return "尚无记录。";
            StringBuilder builder = new StringBuilder();
            int shown = Mathf.Min(records.Count, 20);
            for (int index = 0; index < shown; index++)
            {
                AttemptRecord record = records[index];
                if (record == null || record.decision == null) continue;
                builder.Append(record.studentId).Append(" ｜ ").Append(record.taskId)
                    .Append(" ｜ 第 ").Append(record.attemptNumber).Append(" 次 ｜ ")
                    .Append(TrainingLabels.State(record.decision.state)).Append(" ｜ ")
                    .Append(TrainingLabels.Action(record.decision.action))
                    .Append(" ｜ 明确错误 ").Append(record.errorCodes != null ? record.errorCodes.Count : 0)
                    .Append(" ｜ 交互问题 ").Append(record.interactionIssues != null ? record.interactionIssues.Count : 0)
                    .Append(record.isDemo ? " ｜ 演示规则" : string.Empty).Append('\n');
                builder.Append("    UTC ").Append(record.endedUtc).Append(" ｜ ").Append(record.decision.reason)
                    .Append('\n');
            }

            if (records.Count > shown)
            {
                builder.Append("……仅显示最近 ").Append(shown).Append(" 条，共 ").Append(records.Count)
                    .Append(" 条；完整记录请导出 CSV。\n");
            }

            return builder.ToString();
        }

        private void HandleStartClicked()
        {
            if (onStartRequested != null && studentInput != null)
            {
                onStartRequested(studentInput.text);
            }
        }

        private void HandleStartSubmit(string _)
        {
            HandleStartClicked();
        }

        private void SetActivePanel(GameObject active)
        {
            if (startPanel != null) startPanel.SetActive(startPanel == active);
            if (resultPanel != null) resultPanel.SetActive(resultPanel == active);
            if (recordsPanel != null) recordsPanel.SetActive(recordsPanel == active);
        }

        private void SetCanvasVisible(bool visible)
        {
            if (canvas != null) canvas.enabled = visible;
            if (raycaster != null) raycaster.enabled = visible;
        }

        private void LateUpdate()
        {
            if (canvas == null || !canvas.enabled) return;
            FollowCamera();
        }

        private void PlaceInFrontOfUser(bool immediate)
        {
            if (canvasRect == null) return;
            Camera cam = Camera.main;
            if (cam == null) return;
            transform.localScale = Vector3.one * CanvasWorldScale;
            Vector3 forward = cam.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
            forward.Normalize();
            Vector3 target = cam.transform.position + forward * FollowDistance + Vector3.up * FollowHeight;
            Quaternion rotation = Quaternion.LookRotation(target - cam.transform.position);
            rotation = Quaternion.Euler(0f, rotation.eulerAngles.y, 0f);
            if (immediate)
            {
                transform.position = target;
                transform.rotation = rotation;
            }
        }

        private void FollowCamera()
        {
            Camera cam = Camera.main;
            if (cam == null || canvasRect == null) return;
            Vector3 forward = cam.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
            forward.Normalize();
            Vector3 target = cam.transform.position + forward * FollowDistance + Vector3.up * FollowHeight;
            transform.position = Vector3.Lerp(transform.position, target, Time.deltaTime * FollowSpeed);
            Vector3 look = transform.position - cam.transform.position;
            look.y = 0f;
            if (look.sqrMagnitude > 0.0001f)
            {
                Quaternion targetRotation = Quaternion.LookRotation(look);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation,
                    Time.deltaTime * FollowSpeed);
            }
        }

        private GameObject CreatePanelRoot(string name)
        {
            GameObject panel = new GameObject(name, typeof(RectTransform));
            panel.transform.SetParent(transform, false);
            RectTransform rect = (RectTransform)panel.transform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(20f, 20f);
            rect.offsetMax = new Vector2(-20f, -20f);
            VerticalLayoutGroup layout = panel.AddComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(4, 4, 4, 4);
            layout.spacing = 10f;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            return panel;
        }

        private static GameObject CreateRow(string name, Transform parent)
        {
            GameObject row = new GameObject(name, typeof(RectTransform));
            row.transform.SetParent(parent, false);
            HorizontalLayoutGroup layout = row.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 10f;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            LayoutElement rowLayout = row.AddComponent<LayoutElement>();
            rowLayout.minHeight = ButtonHeight;
            rowLayout.preferredHeight = ButtonHeight;
            return row;
        }

        private Button CreateButton(Transform parent, string text)
        {
            GameObject go = new GameObject(text, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            Image image = go.AddComponent<Image>();
            image.color = new Color(0.2f, 0.32f, 0.5f, 1f);

            Button button = go.AddComponent<Button>();
            button.targetGraphic = image;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            ColorBlock colors = button.colors;
            colors.normalColor = new Color(0.2f, 0.32f, 0.5f, 1f);
            colors.highlightedColor = new Color(0.3f, 0.45f, 0.68f, 1f);
            colors.pressedColor = new Color(0.14f, 0.22f, 0.36f, 1f);
            colors.disabledColor = new Color(0.22f, 0.25f, 0.3f, 0.7f);
            colors.selectedColor = new Color(0.2f, 0.32f, 0.5f, 1f);
            button.colors = colors;

            LayoutElement layout = go.AddComponent<LayoutElement>();
            layout.minHeight = ButtonHeight;
            layout.flexibleWidth = 1f;

            TextMeshProUGUI label = CreateLabel("Label", go.transform, text, LabelFontSize,
                TextAlignmentOptions.Center, Color.white);
            label.raycastTarget = false;
            RectTransform labelRect = (RectTransform)label.transform;
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = Vector2.zero;
            labelRect.offsetMax = Vector2.zero;
            return button;
        }

        private TMP_InputField CreateInputField(string name, Transform parent, string initial, string placeholder)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            Image image = go.AddComponent<Image>();
            image.color = new Color(0.16f, 0.18f, 0.22f, 1f);

            TMP_InputField field = go.AddComponent<TMP_InputField>();
            field.targetGraphic = image;
            field.transition = Selectable.Transition.None;
            field.characterLimit = M02StudentIdRules.MaxLength;
            field.lineType = TMP_InputField.LineType.SingleLine;

            GameObject area = new GameObject("TextArea", typeof(RectTransform));
            area.transform.SetParent(go.transform, false);
            area.AddComponent<RectMask2D>();
            RectTransform areaRect = (RectTransform)area.transform;
            areaRect.anchorMin = Vector2.zero;
            areaRect.anchorMax = Vector2.one;
            areaRect.offsetMin = new Vector2(8f, 4f);
            areaRect.offsetMax = new Vector2(-8f, -4f);

            TextMeshProUGUI text = CreateLabel("Text", area.transform, initial ?? string.Empty, LabelFontSize,
                TextAlignmentOptions.Left, Color.white);
            text.raycastTarget = false;
            Stretch(text.rectTransform);

            TextMeshProUGUI hint = CreateLabel("Placeholder", area.transform, placeholder ?? string.Empty,
                LabelFontSize, TextAlignmentOptions.Left, new Color(0.45f, 0.48f, 0.52f));
            hint.raycastTarget = false;
            Stretch(hint.rectTransform);

            field.textViewport = areaRect;
            field.textComponent = text;
            field.placeholder = hint;
            field.text = initial ?? string.Empty;
            go.AddComponent<TexCore_InputFieldBridge>();
            return field;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private TextMeshProUGUI CreateLabel(string name, Transform parent, string content,
            float fontSize, TextAlignmentOptions alignment, Color color)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
            text.text = content ?? string.Empty;
            text.fontSize = fontSize;
            text.alignment = alignment;
            text.color = color;
            text.raycastTarget = false;
            text.overflowMode = TextOverflowModes.Overflow;
            TMP_FontAsset font = ResolveCjkFont() ?? TMP_Settings.defaultFontAsset;
            if (font != null) text.font = font;
            return text;
        }

        private static TextMeshProUGUI FindLabel(Transform root, string name)
        {
            if (root == null) return null;
            TextMeshProUGUI[] labels = root.GetComponentsInChildren<TextMeshProUGUI>(true);
            for (int index = 0; index < labels.Length; index++)
            {
                if (labels[index] != null && labels[index].name == name) return labels[index];
            }

            return null;
        }

        private static void AddMinHeight(GameObject target, float height)
        {
            if (target == null) return;
            LayoutElement layout = target.GetComponent<LayoutElement>();
            if (layout == null) layout = target.AddComponent<LayoutElement>();
            layout.minHeight = height;
        }

        private static void ApplyUiLayer(GameObject root)
        {
            if (root == null) return;
            int uiLayer = LayerMask.NameToLayer("UI");
            if (uiLayer < 0) return;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int index = 0; index < all.Length; index++)
            {
                all[index].gameObject.layer = uiLayer;
            }
        }

        private static TMP_FontAsset ResolveCjkFont()
        {
            if (cjkFont != null) return cjkFont;
            List<TMP_FontAsset> candidates = new List<TMP_FontAsset>();
            foreach (TextMeshProUGUI text in FindObjectsOfType<TextMeshProUGUI>(true))
            {
                if (text != null && text.font != null && !candidates.Contains(text.font))
                {
                    candidates.Add(text.font);
                }
            }

            if (TMP_Settings.defaultFontAsset != null && !candidates.Contains(TMP_Settings.defaultFontAsset))
            {
                candidates.Add(TMP_Settings.defaultFontAsset);
            }

            if (TMP_Settings.fallbackFontAssets != null)
            {
                foreach (TMP_FontAsset fallback in TMP_Settings.fallbackFontAssets)
                {
                    if (fallback != null && !candidates.Contains(fallback)) candidates.Add(fallback);
                }
            }

            foreach (TMP_FontAsset candidate in candidates)
            {
                if (candidate.HasCharacter('学') && candidate.HasCharacter('生'))
                {
                    cjkFont = candidate;
                    return candidate;
                }
            }

            return null;
        }
    }
}
