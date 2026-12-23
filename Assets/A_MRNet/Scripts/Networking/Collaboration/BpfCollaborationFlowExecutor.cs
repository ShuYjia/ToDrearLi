using System;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// Host 侧流程导航执行器：把 Client 的 FlowNavigate 请求映射到原
    /// NodePanelBase / TexCore_PlaneManager / TexCore_VideoTopic 入口，
    /// 不绕过原步骤前置条件（例如未提交题目不允许下一步）。
    /// </summary>
    public static class BpfCollaborationFlowExecutor
    {
        public static BpfAuthorityExecutionResult Execute(in BpfRequestEnvelope request)
        {
            BpfFlowAction action;
            if (!Enum.TryParse(request.ActionKey, out action) &&
                !Enum.TryParse(BpfCollabJson.Get(request.SpecialState, "flow", request.ActionKey), out action))
            {
                return BpfAuthorityExecutionResult.Reject("unknown_flow_action");
            }

            string targetNode = BpfCollabJson.Get(request.SpecialState, "targetNode", request.NodeName ?? string.Empty);
            string targetTopic = BpfCollabJson.Get(request.SpecialState, "targetTopic", string.Empty);

            BpfCollaborationRuntime runtime = BpfCollaborationRuntime.Instance;
            bool previousRemote = BpfStepAuthority.IsRemoteApplying;
            BpfStepAuthority.SetRemoteApplying(true);
            try
            {
                switch (action)
                {
                    case BpfFlowAction.SelectModule:
                        return SelectModule(targetNode, targetTopic, runtime);
                    case BpfFlowAction.SelectTopic:
                        return SelectTopic(targetNode, targetTopic, runtime);
                    case BpfFlowAction.NextTopic:
                        return NextTopic(request.NodeName ?? targetNode);
                    case BpfFlowAction.Skip:
                        return Skip();
                    case BpfFlowAction.Confirm:
                        return Confirm();
                    case BpfFlowAction.Exit:
                        return BpfAuthorityExecutionResult.Reject("flow_exit_not_supported");
                    default:
                        return BpfAuthorityExecutionResult.Reject("unknown_flow_action");
                }
            }
            finally
            {
                BpfStepAuthority.SetRemoteApplying(previousRemote);
            }
        }

        private static BpfAuthorityExecutionResult SelectModule(string targetNode, string targetTopic,
            BpfCollaborationRuntime runtime)
        {
            if (!BpfCollaborationScope.IsSupportedNode(targetNode))
            {
                return BpfAuthorityExecutionResult.Reject("target_node_out_of_scope");
            }

            if (runtime == null)
            {
                return BpfAuthorityExecutionResult.Reject("runtime_missing");
            }

            NodePanelBase node = FindNode(targetNode);
            if (!string.IsNullOrEmpty(targetTopic))
            {
                if (!TopicExists(node, targetTopic))
                {
                    return BpfAuthorityExecutionResult.Reject("topic_not_found");
                }
            }
            else
            {
                targetTopic = FirstTopicName(node);
            }

            if (string.IsNullOrEmpty(targetTopic))
            {
                return BpfAuthorityExecutionResult.Reject("topic_missing");
            }

            if (!runtime.TrySwitchRemoteFlow(targetNode, targetTopic))
            {
                return BpfAuthorityExecutionResult.Reject("module_switch_failed");
            }

            return BpfAuthorityExecutionResult.Ok(true, targetNode + "/" + targetTopic);
        }

        private static BpfAuthorityExecutionResult SelectTopic(string targetNode, string targetTopic,
            BpfCollaborationRuntime runtime)
        {
            if (string.IsNullOrEmpty(targetTopic))
            {
                return BpfAuthorityExecutionResult.Reject("target_topic_missing");
            }

            if (string.IsNullOrEmpty(targetNode))
            {
                targetNode = BpfStepAuthority.ActiveNodeName();
            }

            if (!BpfCollaborationScope.IsSupportedNode(targetNode))
            {
                return BpfAuthorityExecutionResult.Reject("target_node_out_of_scope");
            }

            if (runtime == null)
            {
                return BpfAuthorityExecutionResult.Reject("runtime_missing");
            }

            NodePanelBase node = FindNode(targetNode);
            if (!TopicExists(node, targetTopic))
            {
                return BpfAuthorityExecutionResult.Reject("topic_not_found");
            }

            if (!runtime.TrySwitchRemoteFlow(targetNode, targetTopic))
            {
                return BpfAuthorityExecutionResult.Reject("topic_switch_failed");
            }

            return BpfAuthorityExecutionResult.Ok(true, targetNode + "/" + targetTopic);
        }

        private static BpfAuthorityExecutionResult NextTopic(string nodeName)
        {
            NodePanelBase node = FindNode(string.IsNullOrEmpty(nodeName) ? BpfStepAuthority.ActiveNodeName() : nodeName);
            if (node == null || node.activeChild == null || node.activeChild.datas == null)
            {
                return BpfAuthorityExecutionResult.Reject("active_node_missing");
            }

            if (!BpfCollaborationScope.IsSupportedNode(node.datas.name))
            {
                return BpfAuthorityExecutionResult.Reject("node_out_of_scope");
            }

            PanelTopicBase active = node.activeChild;
            if (!active.isSubmit)
            {
                // 未完成必要步骤/未提交，拒绝推进；保持与隐藏“下一步”按钮一致的原门禁。
                return BpfAuthorityExecutionResult.Reject("topic_not_submitted");
            }

            int nextIndex = active.datas.GetIndexSelf() + 1;
            if (nextIndex < node.datas.childData.Count)
            {
                node.NextTopic();
            }
            else
            {
                node.ClickNext();
            }

            return BpfAuthorityExecutionResult.Ok(true, node.datas.name);
        }

        private static BpfAuthorityExecutionResult Skip()
        {
            PanelTopicBase active = BpfStepAuthority.ResolveActiveTopicPanel();
            if (active == null || active.datas == null)
            {
                return BpfAuthorityExecutionResult.Reject("active_topic_missing");
            }

            if (!BpfCollaborationScope.IsSupportedNode(BpfStepAuthority.ActiveNodeName()))
            {
                return BpfAuthorityExecutionResult.Reject("node_out_of_scope");
            }

            TexCore_VideoTopic video = active as TexCore_VideoTopic;
            if (video == null)
            {
                return BpfAuthorityExecutionResult.Reject("skip_not_available");
            }

            video.Skip();
            BpfNetLog.Info("Bpf|Flow", "video_skip_executed",
                "Host 权威跳过视频题：" + active.datas.name);
            return BpfAuthorityExecutionResult.Ok(true);
        }

        private static BpfAuthorityExecutionResult Confirm()
        {
            PanelTopicBase active = BpfStepAuthority.ResolveActiveTopicPanel();
            if (active == null || active.datas == null)
            {
                return BpfAuthorityExecutionResult.Reject("active_topic_missing");
            }

            if (!BpfCollaborationScope.IsSupportedNode(BpfStepAuthority.ActiveNodeName()))
            {
                return BpfAuthorityExecutionResult.Reject("node_out_of_scope");
            }

            if (active.isSubmit)
            {
                return BpfAuthorityExecutionResult.Ok(false);
            }

            // 确认只对具备显式确认入口的题型生效；未完成必要步骤时拒绝。
            active.Submit();
            return BpfAuthorityExecutionResult.Ok(true);
        }

        public static NodePanelBase FindNode(string nodeName)
        {
            if (string.IsNullOrEmpty(nodeName))
            {
                return null;
            }

            NodePanelBase[] nodes = UnityEngine.Object.FindObjectsOfType<NodePanelBase>(true);
            for (int i = 0; i < nodes.Length; i++)
            {
                NodePanelBase node = nodes[i];
                if (node != null && node.datas != null &&
                    string.Equals(node.datas.name, nodeName, StringComparison.Ordinal))
                {
                    return node;
                }
            }

            return null;
        }

        private static bool TopicExists(NodePanelBase node, string topicName)
        {
            if (string.IsNullOrEmpty(topicName))
            {
                return false;
            }

            if (node != null && node.datas != null && node.datas.childData != null)
            {
                for (int i = 0; i < node.datas.childData.Count; i++)
                {
                    TexCore_DataClass child = node.datas.childData[i];
                    if (child != null && string.Equals(child.name, topicName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                return false;
            }

            // 节点面板尚未实例化时退回配置树校验。
            try
            {
                if (TexCore_ConfigManager.self != null && TexCore_ConfigManager.self.datas != null &&
                    TexCore_ConfigManager.self.datas.datas != null)
                {
                    TexCore_DataClass data = TexCore_ConfigManager.self.datas.datas.Find(topicName);
                    return data != null;
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private static string FirstTopicName(NodePanelBase node)
        {
            if (node != null && node.datas != null && node.datas.childData != null &&
                node.datas.childData.Count > 0 && node.datas.childData[0] != null)
            {
                return node.datas.childData[0].name;
            }

            return string.Empty;
        }
    }
}
