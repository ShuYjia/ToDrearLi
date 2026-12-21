using UnityEngine;

namespace MRAdaptiveTraining
{
    [CreateAssetMenu(menuName = "MR 教学/任务评价规则", fileName = "M02TrainingPolicy")]
    public sealed class TrainingPolicyAsset : ScriptableObject
    {
        [Tooltip("规则初值为演示配置，需教师针对 M02 确认后才可视为有效教学标准；确认前请保持 teacherConfirmedForTask 为 false。")]
        public TrainingPolicy rules = new TrainingPolicy();
    }
}
