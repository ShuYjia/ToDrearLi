using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using System;
using Unity.VisualScripting;
using TMPro;
using Bpf.Diagnostics;
using Bpf.Networking;

[Serializable]
public class NodeObjs
{
    public GameObject nodePrefab;
    public List<TopicObjs> nodeObjs;
}
[Serializable]
public class TopicObjs
{
    public GameObject topicPrefab;
    public List<StepObjs> topicObjs;
}
[Serializable]
public class StepObjs
{
    public int stepIndex;
    public List<GameObject> stepObjs;

    private List<TexCore_InteracterBase> stepScripts;

    public List<TexCore_InteracterBase> StepScripts 
    {
        get
        {
            if (stepScripts == null)
            {
                stepScripts = new List<TexCore_InteracterBase>();
                if (stepObjs != null)
                {
                    foreach (var item in stepObjs)
                    {
                        if (item == null)
                        {
                            continue;
                        }

                        TexCore_InteracterBase[] s = item.GetComponents<TexCore_InteracterBase>();
                        foreach (var items in s)
                        {
                            stepScripts.Add(items);
                        }
                    }
                }
            }
            return stepScripts;
        }
        private set { }
    }

    /// <summary>
    /// Clears the reporter cache after a runtime level bootstrap replaces the
    /// serialized step object list.
    /// </summary>
    public void InvalidateStepScripts()
    {
        stepScripts = null;
    }
}

public class TexCore_StepObj : MonoBehaviour
{
    /// <summary>场景内唯一的步骤表（联机补齐时按它定位报告器）。</summary>
    public static TexCore_StepObj self { get; private set; }

    public TextMeshProUGUI log;
    public List<NodeObjs> interacterObjs;

    public TexCore_InteracterBase activeInteracter;

    private bool hasLastContext;
    private int lastNodeIndex;
    private int lastTopicIndex;
    private int lastStepIndex;

    public bool HasLastStateContext => hasLastContext;

    private void Awake()
    {
        self = this;
        NormalizeStepEnterTopics();
    }

    /// <summary>
    /// 运行时兜底：让步骤树内每个报告器的 enterTopic 与所在位置保持一致，
    /// 同时补齐非序列化的节点/题目索引，旧场景副本也遵守同一三态规则。
    /// </summary>
    private void NormalizeStepEnterTopics()
    {
        if (interacterObjs == null)
        {
            return;
        }

        for (int i = 0; i < interacterObjs.Count; i++)
        {
            NodeObjs node = interacterObjs[i];
            if (node == null || node.nodeObjs == null)
            {
                continue;
            }

            for (int j = 0; j < node.nodeObjs.Count; j++)
            {
                TopicObjs topic = node.nodeObjs[j];
                if (topic == null || topic.topicObjs == null)
                {
                    continue;
                }

                for (int a = 0; a < topic.topicObjs.Count; a++)
                {
                    StepObjs step = topic.topicObjs[a];
                    if (step == null)
                    {
                        continue;
                    }

                    foreach (TexCore_InteracterBase item in step.StepScripts)
                    {
                        if (item == null)
                        {
                            continue;
                        }

                        EnterTopic enter = item.enterTopic;
                        if (enter == null)
                        {
                            enter = new EnterTopic(node.nodePrefab, topic.topicPrefab, step.stepIndex);
                            item.enterTopic = enter;
                        }
                        else
                        {
                            if (enter.enterNode == null)
                            {
                                enter.enterNode = node.nodePrefab;
                            }

                            if (enter.enterTopic == null)
                            {
                                enter.enterTopic = topic.topicPrefab;
                            }

                            enter.enterStep = step.stepIndex;
                        }

                        enter.nodeIndex = i;
                        enter.topicIndex = j;
                    }
                }
            }
        }
    }

    public void OnEnable()
    {
        TexCore_EventCenter.AddListener<int, int, int>(TexCore_EventType.设置物体状态, MessageState);
        TexCore_EventCenter.AddListener<int, int, int>(TexCore_EventType.触发物体, Trigger);
    }

    public void OnDisable()
    {
        TexCore_EventCenter.RemoveListener<int, int, int>(TexCore_EventType.设置物体状态, MessageState);
        TexCore_EventCenter.RemoveListener<int, int, int>(TexCore_EventType.触发物体, Trigger);
    }

    void OnDestroy()
    {
        if (self == this)
        {
            self = null;
        }

        TexCore_EventCenter.RemoveAllListener();
    }

    /// <summary>
    /// 按当前节点/题目/步骤统一刷新步骤物体：
    /// 之前步骤已完成，当前步骤等待触发，之后步骤未完成。
    /// </summary>
    public void MessageState(int _node, int _topic, int _step)
    {
        if (!TryCacheContext(_node, _topic, _step))
        {
            return;
        }

        int activeSteps = ApplyStateForContext(_node, _topic, _step);
        BpfLog.Info(BpfLogCategory.Scene, "step_obj.message_state", "步骤状态已应用", null,
            BpfLogField.Of("node", _node),
            BpfLogField.Of("topic", _topic),
            BpfLogField.Of("step", _step),
            BpfLogField.Of("active_steps", activeSteps));
    }

    /// <summary>
    /// 按最近一次有效的节点/题目/步骤上下文重新应用步骤状态。
    /// 供 M02/M05 等运行时替换 StepObjs 绑定后立即刷新显隐。
    /// </summary>
    public bool ReapplyCurrentState()
    {
        if (!hasLastContext || !TryCacheContext(lastNodeIndex, lastTopicIndex, lastStepIndex))
        {
            return false;
        }

        ApplyStateForContext(lastNodeIndex, lastTopicIndex, lastStepIndex);
        return true;
    }

    private bool TryCacheContext(int node, int topic, int step)
    {
        if (interacterObjs == null || node < 0 || node >= interacterObjs.Count || topic < 0 || step < 0)
        {
            return false;
        }

        NodeObjs nodeObjs = interacterObjs[node];
        if (nodeObjs == null || nodeObjs.nodeObjs == null ||
            topic >= nodeObjs.nodeObjs.Count)
        {
            return false;
        }

        TopicObjs topicObjs = nodeObjs.nodeObjs[topic];
        if (topicObjs == null || topicObjs.topicObjs == null)
        {
            return false;
        }

        // 允许 step == Count 表示整个题目已走完，其余越界上下文视为无效。
        if (step > topicObjs.topicObjs.Count)
        {
            return false;
        }

        hasLastContext = true;
        lastNodeIndex = node;
        lastTopicIndex = topic;
        lastStepIndex = step;
        return true;
    }

    private int ApplyStateForContext(int node, int topic, int step)
    {
        HashSet<TexCore_InteracterBase> applied = new HashSet<TexCore_InteracterBase>();
        int activeSteps = 0;
        for (int i = 0; i < interacterObjs.Count; i++)
        {
            NodeObjs nodeObjs = interacterObjs[i];
            if (nodeObjs == null || nodeObjs.nodeObjs == null)
            {
                continue;
            }

            for (int j = 0; j < nodeObjs.nodeObjs.Count; j++)
            {
                TopicObjs topicObjs = nodeObjs.nodeObjs[j];
                if (topicObjs == null || topicObjs.topicObjs == null)
                {
                    continue;
                }

                for (int a = 0; a < topicObjs.topicObjs.Count; a++)
                {
                    StepObjs stepObjs = topicObjs.topicObjs[a];
                    if (stepObjs == null)
                    {
                        continue;
                    }

                    int relation = CompareContext(node, topic, step, i, j, stepObjs.stepIndex);
                    FinishState desired = relation < 0
                        ? FinishState.已完成
                        : relation == 0
                            ? FinishState.等待触发
                            : FinishState.未完成;

                    foreach (TexCore_InteracterBase item in stepObjs.StepScripts)
                    {
                        if (item == null || !applied.Add(item))
                        {
                            continue;
                        }

                        item.SetState(desired);
                    }

                    if (stepObjs.stepObjs != null)
                    {
                        for (int m = 0; m < stepObjs.stepObjs.Count; m++)
                        {
                            GameObject stepObject = stepObjs.stepObjs[m];
                            if (stepObject != null && stepObject.activeSelf)
                            {
                                activeSteps++;
                            }
                        }
                    }
                }
            }
        }

        return activeSteps;
    }

    private static int CompareContext(int currentNode, int currentTopic, int currentStep,
        int node, int topic, int step)
    {
        if (node != currentNode)
        {
            return node < currentNode ? -1 : 1;
        }

        if (topic != currentTopic)
        {
            return topic < currentTopic ? -1 : 1;
        }

        return step.CompareTo(currentStep);
    }

    /// <summary>
    /// Client 侧网络追平：Host 已经走过的步骤在本机标记为“用户已完成”。
    /// 步骤显隐由 MessageState 的三态映射统一处理，这里补齐前置条件所需的
    /// WasCompletedByUser 标记，避免客户端后续步骤被锁死。
    /// </summary>
    public void ApplyNetworkStepProgress(int nodeIndex, int topicIndex, int currentStep)
    {
        if (interacterObjs == null || nodeIndex < 0 || nodeIndex >= interacterObjs.Count)
        {
            return;
        }

        NodeObjs node = interacterObjs[nodeIndex];
        if (node == null || node.nodeObjs == null ||
            topicIndex < 0 || topicIndex >= node.nodeObjs.Count)
        {
            return;
        }

        TopicObjs topic = node.nodeObjs[topicIndex];
        if (topic == null || topic.topicObjs == null)
        {
            return;
        }

        int limit = Mathf.Min(currentStep, topic.topicObjs.Count);
        for (int s = 0; s < limit; s++)
        {
            StepObjs step = topic.topicObjs[s];
            if (step == null)
            {
                continue;
            }

            foreach (TexCore_InteracterBase item in step.StepScripts)
            {
                if (item == null)
                {
                    continue;
                }

                IBpfNetworkStepReporter reporter = item as IBpfNetworkStepReporter;
                if (reporter != null)
                {
                    reporter.MarkCompletedByNetwork();
                }
            }
        }
    }

    public void Trigger(int _node, int _topic, int _step)
    {
        if (interacterObjs[_node].nodeObjs[_topic].topicObjs.Count <= _step)
            return;
        foreach (var item in interacterObjs[_node].nodeObjs[_topic].topicObjs[_step].StepScripts)
        {
            item.SetState(FinishState.触发);
            BpfLog.Info(BpfLogCategory.Scene, "step.entered", "执行步骤", null,
                BpfLogField.Of("step", item.transform.parent.name),
                BpfLogField.Of("state", item.state));
        }

        //int nodeState = _node.CompareTo(enterTopic.nodeIndex);//确定是不是当前node
        //int topicState = _topic.CompareTo(enterTopic.topicIndex);
        //int stepState = _step.CompareTo(enterTopic.enterStep);

        //if (nodeState == 0 && topicState == 0 && stepState == 0)//正在做当前题
        //{
        //    SetState(FinishState.触发);
        //}

    }


}
