using System;
using System.Collections.Generic;
using UnityEngine;

namespace MRAdaptiveTraining
{
    /// <summary>
    /// M02 自适应训练当前接入的稳定任务标识与本地记录目录约定。
    /// 训练单位固定为完整 M02 流程（U 盘接入 + 27 个安装步骤 + IP 配置 + 完成步骤）。
    /// </summary>
    public static class M02TrainingContract
    {
        public const string TaskId = "M02_ServerInstall";
        public const string TaskDisplayName = "M02 服务器系统安装";
        public const string NodeName = "02服务器系统安装";
        public const string PolicyResourcePath = "AdaptiveTraining/M02TrainingPolicy";
        public const string RecordSubdirectory = "MRAdaptiveTraining/Records";
    }

    public enum LearningState { PendingReview, Basic, Proficient, NeedsPractice }
    public enum TrainingAction { Repeat, Continue, TeacherReview }

    // M02 首期采用参考包默认值作为可编辑初值。这些数值是演示配置，
    // 教师针对 M02 确认前不代表有效的教学阈值或教学标准。
    [Serializable]
    public sealed class TrainingPolicy
    {
        public string policyVersion = "demo-v1";
        public int baselineOptionalRepeats = 2;
        public int minimumOptionalRepeats = 0;
        public int maximumAdditionalRepeats = 2;
        public int maximumTotalAttempts = 5;
        public int cleanAttemptsForMastery = 2;
        public int errorsForNeedsPractice = 2;
        [Tooltip("教师针对 M02 确认规则值前必须保持 false；未确认时界面和记录均标明演示配置。")]
        public bool teacherConfirmedForTask;

        public string Validate()
        {
            if (string.IsNullOrWhiteSpace(policyVersion)) return "规则版本不能为空。";
            if (baselineOptionalRepeats < 0 || minimumOptionalRepeats < 0 || minimumOptionalRepeats > baselineOptionalRepeats)
                return "重复次数必须非负，最低次数不能超过基准次数。";
            if (maximumAdditionalRepeats < 0 || maximumTotalAttempts < 1 || maximumTotalAttempts > 1000)
                return "额外次数必须非负，总尝试上限必须在 1～1000 之间。";
            if ((long)baselineOptionalRepeats + 1 > maximumTotalAttempts) return "总尝试上限不能小于基准训练量。";
            if (cleanAttemptsForMastery < 1 || cleanAttemptsForMastery > maximumTotalAttempts || errorsForNeedsPractice < 1)
                return "熟练所需次数或错误阈值无效。";
            return null;
        }

        public TrainingPolicy Snapshot() { return (TrainingPolicy)MemberwiseClone(); }
    }

    [Serializable]
    public sealed class TrainingDecision
    {
        public LearningState state;
        public TrainingAction action;
        public string reason;
        public int plannedTotalAttempts;
    }

    [Serializable]
    public sealed class AttemptRecord
    {
        public int schemaVersion = 1;
        public string attemptId;
        public string sessionId;
        public string studentId;
        public string taskId;
        public string startedUtc;
        public string endedUtc;
        public string policyVersion;
        public TrainingPolicy policySnapshot;
        public int attemptNumber;
        public double durationSeconds;
        public bool requiredStepsCompleted;
        public bool errorTrackingAvailable;
        public bool telemetryReliable;
        public bool isDemo;
        public bool interrupted;
        public string interruptionReason;
        public List<string> errorCodes = new List<string>();
        public List<string> interactionIssues = new List<string>();
        public TrainingDecision decision;
    }

    public static class TrainingLabels
    {
        public const string DemoPolicyNotice =
            "规则初值为演示配置，需教师针对 M02 确认，不代表已验证的教学标准。";

        public static string State(LearningState state)
        {
            switch (state)
            {
                case LearningState.Proficient: return "掌握较好";
                case LearningState.Basic: return "基本掌握";
                case LearningState.NeedsPractice: return "需要加强";
                default: return "待核实";
            }
        }

        public static string Action(TrainingAction action)
        {
            switch (action)
            {
                case TrainingAction.Repeat: return "继续练习";
                case TrainingAction.Continue: return "进入后续教学";
                default: return "等待教师处理";
            }
        }

        public static string PolicyNotice(TrainingPolicy policy)
        {
            string version = policy != null && !string.IsNullOrWhiteSpace(policy.policyVersion)
                ? policy.policyVersion
                : "未配置";
            if (policy != null && policy.teacherConfirmedForTask)
            {
                return "规则版本：" + version + "（教师已确认适用于 M02）。";
            }

            return DemoPolicyNotice + " 规则版本：" + version + "。";
        }
    }
}
