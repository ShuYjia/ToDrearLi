using System;

namespace MRAdaptiveTraining
{
    /// <summary>
    /// M02 开始界面输入的学生编号校验：只做本机训练记录所需的非空与长度约束，
    /// 不依赖登录状态或联网身份。
    /// </summary>
    public static class M02StudentIdRules
    {
        public const int MaxLength = 64;
        public const string EmptyError = "学生编号不能为空。";
        public const string TooLongError = "学生编号不能超过 64 个字符。";
        public const string ControlCharacterError = "学生编号不能包含换行或控制字符。";

        public static bool TryValidate(string raw, out string studentId, out string error)
        {
            studentId = (raw ?? string.Empty).Trim();
            error = null;
            if (studentId.Length == 0)
            {
                error = EmptyError;
                return false;
            }

            if (studentId.Length > MaxLength)
            {
                error = TooLongError;
                return false;
            }

            for (int index = 0; index < studentId.Length; index++)
            {
                if (char.IsControl(studentId[index]))
                {
                    error = ControlCharacterError;
                    return false;
                }
            }

            return true;
        }
    }
}
