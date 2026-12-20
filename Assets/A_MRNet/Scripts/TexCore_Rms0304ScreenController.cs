using Bpf.Networking;
using TMPro;
using UnityEngine;

/// <summary>
/// RMS 03/04 步骤屏幕展示控制：只按当前活动题目与步骤切换页面文本、步骤按钮与结果页显隐，
/// 不参与步骤完成裁决，也不发送任何联机消息（步骤权威仍由 TexCore_PressableButtonStep + BpfStepAuthority 负责）。
/// 题目完成后停留在结果页，由屏幕上的“下一步”按钮调用 <see cref="ContinueToNext"/> 进入下一模块。
/// </summary>
public sealed class TexCore_Rms0304ScreenController : MonoBehaviour
{
    public string nodeName;
    public string topicName;
    public string pageTitle;
    public GameObject viewport;
    public TextMeshProUGUI titleText;
    public TextMeshProUGUI bodyText;
    public GameObject[] stepButtons;
    public GameObject successPage;
    public GameObject failPage;
    public GameObject continueButton;

    private Panel_Operate activeTopic;
    private int shownStep = -1;
    private bool shownSubmit;
    private bool rendered;

    private void LateUpdate()
    {
        Panel_Operate topic = ResolveActiveTopic();
        bool visible = topic != null;
        if (viewport != null && viewport.activeSelf != visible) viewport.SetActive(visible);
        if (!visible)
        {
            activeTopic = null;
            rendered = false;
            shownStep = -1;
            shownSubmit = false;
            return;
        }

        if (!ReferenceEquals(topic, activeTopic))
        {
            activeTopic = topic;
            rendered = false;
        }

        bool submitted = topic.isSubmit;
        int stepCount = stepButtons != null ? stepButtons.Length : 0;
        int step = submitted || stepCount == 0 ? -1 : Mathf.Clamp(topic.stepIndex, 0, stepCount - 1);
        if (rendered && shownSubmit == submitted && shownStep == step) return;

        rendered = true;
        shownSubmit = submitted;
        shownStep = step;
        Render(topic, submitted, step);
    }

    private void Render(Panel_Operate topic, bool submitted, int step)
    {
        if (stepButtons != null)
        {
            for (int i = 0; i < stepButtons.Length; i++)
            {
                if (stepButtons[i] != null) stepButtons[i].SetActive(!submitted && i == step);
            }
        }

        if (titleText != null) titleText.text = pageTitle;

        if (successPage != null) successPage.SetActive(submitted);
        if (failPage != null) failPage.SetActive(false);
        if (continueButton != null) continueButton.SetActive(submitted);

        if (bodyText != null)
        {
            System.Collections.Generic.List<string> hints = topic.topicData != null ? topic.topicData.hintTexts : null;
            if (submitted)
            {
                // 有结果页文本（03 的 RMS安装成功）时不再显示正文
                bodyText.gameObject.SetActive(successPage == null);
                if (successPage == null && hints != null && hints.Count > 0)
                {
                    bodyText.text = hints[hints.Count - 1];
                }
            }
            else
            {
                bodyText.gameObject.SetActive(true);
                if (hints != null && step >= 0 && step < hints.Count)
                {
                    bodyText.text = hints[step];
                }
            }
        }
    }

    /// <summary>
    /// 完成后由屏幕“下一步”按钮调用：沿现有节点推进规则进入下一题/下一模块。
    /// 联机时只有 Host 可以推进流程，Client 等待 Host 的题目状态镜像。
    /// </summary>
    public void ContinueToNext()
    {
        if (!BpfStepAuthority.IsAuthorityForFlow()) return;

        NodePanelBase node = ResolveActiveNode();
        if (node == null || !node.isActiveAndEnabled || node.activeChild == null) return;
        Panel_Operate topic = node.activeChild as Panel_Operate;
        if (topic == null || !topic.isActiveAndEnabled || !topic.isSubmit || topic.datas == null ||
            topic.datas.name != topicName)
        {
            return;
        }

        int nextTopicIndex = topic.datas.GetIndexSelf() + 1;
        if (node.datas != null && node.datas.childData != null && nextTopicIndex < node.datas.childData.Count)
        {
            node.NextTopic();
        }
        else
        {
            node.ClickNext();
        }
    }

    private NodePanelBase ResolveActiveNode()
    {
        if (string.IsNullOrEmpty(nodeName)) return null;
        TexCore_PlaneManager manager = TexCore_PlaneManager.self;
        if (manager == null) return null;

        NodePanelBase node = manager.activePlane as NodePanelBase;
        if (node == null || node.datas == null || node.datas.name != nodeName) return null;
        return node;
    }

    private Panel_Operate ResolveActiveTopic()
    {
        if (string.IsNullOrEmpty(topicName)) return null;
        TexCore_PlaneManager manager = TexCore_PlaneManager.self;
        if (manager == null) return null;

        // 题目面板是节点面板的 activeChild（挂在 childNodeParent 下），
        // 此时 PlaneManager.activePlane 仍指向节点面板；直接指向题目的情况也兼容。
        Panel_Operate topic = manager.activePlane as Panel_Operate;
        if (topic == null)
        {
            NodePanelBase node = ResolveActiveNode();
            if (node != null && node.activeChild != null && node.activeChild.isActiveAndEnabled)
            {
                topic = node.activeChild as Panel_Operate;
            }
        }

        if (topic == null || !topic.isActiveAndEnabled || topic.datas == null ||
            topic.datas.name != topicName)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(nodeName) && topic.controlPlane != null &&
            topic.controlPlane.datas != null && topic.controlPlane.datas.name != nodeName)
        {
            return null;
        }
        return topic;
    }
}
