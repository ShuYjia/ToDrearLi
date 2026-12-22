using System;

namespace MRAdaptiveTraining
{
    /// <summary>
    /// M02 明确错误路径的稳定错误代码。
    ///
    /// 已审计的明确错误入口：
    /// 1. 安装页面 3 个输入步骤（RootPasswordPair / UserIdentityPair / PasswordPair）
    ///    的 TexCore_M02InputRules 拒绝分支；
    /// 2. IP 配置步骤（YouXian10 应用按钮）的输入框缺失与
    ///    TexCore_ServerInstallIpValidation 拒绝分支。
    ///
    /// 只有上述入口全部绑定并挂接拒绝事件时，适配层才允许把
    /// errorTrackingAvailable 置为 true；否则结果保持“待核实”。
    /// 非学习错误的交互/数据异常必须走 ReportInteractionIssue。
    /// </summary>
    public static class M02TrainingErrorCodes
    {
        public const string InputRejectedFallback = "m02_input_rejected";
        public const string PasswordEmpty = "m02_password_empty";
        public const string PasswordLength = "m02_password_length";
        public const string PasswordComplexity = "m02_password_complexity";
        public const string PasswordWhitespace = "m02_password_whitespace";
        public const string PasswordMismatch = "m02_password_mismatch";
        public const string UserNameLength = "m02_username_length";
        public const string UserNameStart = "m02_username_start";
        public const string UserNameCharacter = "m02_username_character";
        public const string FullNameLength = "m02_fullname_length";
        public const string FullNameLetter = "m02_fullname_letter";
        public const string FullNameCharacter = "m02_fullname_character";
        public const string FullNameEdgeSpace = "m02_fullname_edge_space";
        public const string FullNameDoubleSpace = "m02_fullname_double_space";
        public const string IpInputMissing = "m02_ip_input_missing";
        public const string IpAddressFormat = "m02_ip_address_format";
        public const string IpSubnetMaskFormat = "m02_ip_subnet_mask_format";
        public const string IpGatewayFormat = "m02_ip_gateway_format";
        public const string IpNetworkOrBroadcast = "m02_ip_network_or_broadcast";
        public const string IpGatewaySubnet = "m02_ip_gateway_subnet";

        public const int ExpectedInputValidationModes = 3;
        public const int ExpectedIpConfigurationSteps = 1;

        public static string FromInputValidation(M02InputValidationMode mode, string message)
        {
            switch (message)
            {
                case TexCore_M02InputRules.PasswordEmptyError: return PasswordEmpty;
                case TexCore_M02InputRules.PasswordLengthError: return PasswordLength;
                case TexCore_M02InputRules.PasswordComplexityError: return PasswordComplexity;
                case TexCore_M02InputRules.PasswordWhitespaceError: return PasswordWhitespace;
                case TexCore_M02InputRules.PasswordMismatchError: return PasswordMismatch;
                case TexCore_M02InputRules.UserNameLengthError: return UserNameLength;
                case TexCore_M02InputRules.UserNameStartError: return UserNameStart;
                case TexCore_M02InputRules.UserNameCharacterError: return UserNameCharacter;
                case TexCore_M02InputRules.FullNameLengthError: return FullNameLength;
                case TexCore_M02InputRules.FullNameLetterError: return FullNameLetter;
                case TexCore_M02InputRules.FullNameCharacterError: return FullNameCharacter;
                case TexCore_M02InputRules.FullNameEdgeSpaceError: return FullNameEdgeSpace;
                case TexCore_M02InputRules.FullNameDoubleSpaceError: return FullNameDoubleSpace;
                default: return InputRejectedFallback;
            }
        }

        public static string FromIpValidation(string message)
        {
            switch (message)
            {
                case "IP地址格式不正确": return IpAddressFormat;
                case "子网掩码格式不正确": return IpSubnetMaskFormat;
                case "默认网关格式不正确": return IpGatewayFormat;
                case "IP地址不能是网络地址或广播地址": return IpNetworkOrBroadcast;
                case "默认网关必须是同一子网内的可用主机地址": return IpGatewaySubnet;
                case "IP配置输入框未找到": return IpInputMissing;
                default: return InputRejectedFallback;
            }
        }
    }
}
