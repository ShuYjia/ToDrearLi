using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MixedReality.Toolkit.UX;
using MRAdaptiveTraining;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace MRAdaptiveTraining.Tests
{
    [TestFixture]
    public sealed class M02AdaptiveTrainingSceneTests
    {
        private const string Scene03Path = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";
        private const string PolicyAssetPath = "Assets/A_MRNet/Resources/AdaptiveTraining/M02TrainingPolicy.asset";

        [SetUp]
        public void SetUp()
        {
            TexCore_BusinessManager.ClickInterceptor = null;
        }

        [TearDown]
        public void TearDown()
        {
            TexCore_BusinessManager.ClickInterceptor = null;
        }

        [Test]
        public void Scene03IsWiredToM02AdaptiveTraining()
        {
            WithScene(Scene03Path, scene =>
            {
                M02AdaptiveTrainingAdapter adapter = FindSceneComponent<M02AdaptiveTrainingAdapter>(scene);
                Assert.That(adapter, Is.Not.Null, "03 场景必须挂载 M02 自适应训练适配层。");
                AdaptiveTrainingController controller = FindSceneComponent<AdaptiveTrainingController>(scene);
                Assert.That(controller, Is.Not.Null, "03 场景必须挂载自适应训练控制器。");
                Assert.That(adapter.controller, Is.EqualTo(controller), "适配层必须连接同一场景的控制器。");
                Assert.That(controller.taskId, Is.EqualTo(M02TrainingContract.TaskId));
                Assert.That(controller.useDemoStorage, Is.False);
                Assert.That(controller.policy, Is.Not.Null, "控制器必须连接可编辑规则资产。");
                Assert.That(AssetDatabase.GetAssetPath(controller.policy), Is.EqualTo(PolicyAssetPath));
                Assert.That(controller.policy.rules.baselineOptionalRepeats, Is.EqualTo(2));
                Assert.That(controller.policy.rules.minimumOptionalRepeats, Is.EqualTo(0));
                Assert.That(controller.policy.rules.maximumAdditionalRepeats, Is.EqualTo(2));
                Assert.That(controller.policy.rules.maximumTotalAttempts, Is.EqualTo(5));
                Assert.That(controller.policy.rules.cleanAttemptsForMastery, Is.EqualTo(2));
                Assert.That(controller.policy.rules.errorsForNeedsPractice, Is.EqualTo(2));
                Assert.That(controller.policy.rules.teacherConfirmedForTask, Is.False,
                    "默认规则初值仍是演示配置，必须等待教师针对 M02 确认。");
                Assert.That(adapter.gameObject.activeSelf, Is.True);

                TrainingPolicyAsset resource = Resources.Load<TrainingPolicyAsset>(
                    M02TrainingContract.PolicyResourcePath);
                Assert.That(resource, Is.Not.Null, "规则资产必须位于 Resources 约定路径，供运行期兜底加载。");
            });
        }

        [Test]
        public void StudentIdValidationGatesTrainingSessionAndM02Interaction()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.IsAwaitingStudentId, Is.True);
                Assert.That(harness.bootstrap.IsTrainingGateLocked, Is.True);
                Assert.That(harness.adapter.IsErrorTrackingCoverageComplete, Is.True);

                Assert.That(harness.adapter.TrySubmitStudentId(null), Is.False);
                Assert.That(harness.adapter.TrySubmitStudentId("   "), Is.False);
                Assert.That(harness.adapter.TrySubmitStudentId("S\n1"), Is.False);
                Assert.That(harness.adapter.StartValidationError, Is.Not.Null.And.Not.Empty);
                Assert.That(harness.controller.HasActiveAttempt, Is.False);
                Assert.That(harness.adapter.IsAwaitingStudentId, Is.True);
                Assert.That(harness.bootstrap.IsTrainingGateLocked, Is.True,
                    "学生编号非法时不能解锁 M02 交互。");

                Assert.That(harness.adapter.TrySubmitStudentId("  S2026-01  "), Is.True);
                Assert.That(harness.adapter.IsAwaitingStudentId, Is.False);
                Assert.That(harness.adapter.IsTrainingActive, Is.True);
                Assert.That(harness.controller.HasActiveAttempt, Is.True);
                Assert.That(harness.bootstrap.IsTrainingGateLocked, Is.False);
                Assert.That(harness.controller.LastError, Is.Null);
                Assert.That(harness.adapter.TrySubmitStudentId("S2026-02"), Is.False,
                    "训练开始后不能再次提交学生编号覆盖会话。");
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void ExplicitValidationErrorsAreReportedOncePerOccurrence()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-ERR"), Is.True);
                // Repeated refreshes must not duplicate event subscriptions.
                harness.adapter.RefreshNow();
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.SubscribedValidationHookCount, Is.EqualTo(3));
                Assert.That(harness.adapter.HasIpValidationHook, Is.True);
                Assert.That(harness.adapter.HasCompletionHook, Is.True);

                List<ValidationCase> cases = new List<ValidationCase>
                {
                    new ValidationCase(M02InputValidationMode.PasswordPair, "", "", M02TrainingErrorCodes.PasswordEmpty),
                    new ValidationCase(M02InputValidationMode.PasswordPair, "Aa1!", "Aa1!", M02TrainingErrorCodes.PasswordLength),
                    new ValidationCase(M02InputValidationMode.PasswordPair, "Abcd 123!", "Abcd 123!", M02TrainingErrorCodes.PasswordWhitespace),
                    new ValidationCase(M02InputValidationMode.PasswordPair, "Abcd1234", "Abcd1234", M02TrainingErrorCodes.PasswordComplexity),
                    new ValidationCase(M02InputValidationMode.PasswordPair, "Abcd123!", "Abcd123?", M02TrainingErrorCodes.PasswordMismatch),
                    new ValidationCase(M02InputValidationMode.RootPasswordPair, "", "", M02TrainingErrorCodes.PasswordEmpty),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "ab", "张三", M02TrainingErrorCodes.UserNameLength),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "Abc", "张三", M02TrainingErrorCodes.UserNameStart),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "ab c", "张三", M02TrainingErrorCodes.UserNameCharacter),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "abc", "A", M02TrainingErrorCodes.FullNameLength),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "abc", " 张三", M02TrainingErrorCodes.FullNameEdgeSpace),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "abc", "张  三", M02TrainingErrorCodes.FullNameDoubleSpace),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "abc", "张3", M02TrainingErrorCodes.FullNameCharacter),
                    new ValidationCase(M02InputValidationMode.UserIdentityPair, "abc", "张-", M02TrainingErrorCodes.FullNameLetter),
                };

                int expectedCount = 0;
                for (int index = 0; index < cases.Count; index++)
                {
                    ValidationCase item = cases[index];
                    harness.SubmitValidation(item.mode, item.first, item.second);
                    List<string> codes = harness.ActiveErrorCodes();
                    expectedCount++;
                    Assert.That(codes.Count, Is.EqualTo(expectedCount),
                        "每类明确输入错误只应计一次：" + item.expected);
                    Assert.That(codes[codes.Count - 1], Is.EqualTo(item.expected));
                    if (index == 0)
                    {
                        Assert.That(codes.FindAll(code => code == item.expected).Count, Is.EqualTo(1));
                    }
                }

                List<IpCase> ipCases = new List<IpCase>
                {
                    new IpCase("999.1.1.1", "255.255.255.0", "192.168.1.1", M02TrainingErrorCodes.IpAddressFormat),
                    new IpCase("192.168.1.10", "255.0.255.0", "192.168.1.1", M02TrainingErrorCodes.IpSubnetMaskFormat),
                    new IpCase("192.168.1.10", "255.255.255.0", "not-ip", M02TrainingErrorCodes.IpGatewayFormat),
                    new IpCase("192.168.1.0", "255.255.255.0", "192.168.1.1", M02TrainingErrorCodes.IpNetworkOrBroadcast),
                    new IpCase("192.168.1.10", "255.255.255.0", "192.168.2.1", M02TrainingErrorCodes.IpGatewaySubnet),
                };
                for (int index = 0; index < ipCases.Count; index++)
                {
                    IpCase item = ipCases[index];
                    harness.SubmitIp(item.address, item.subnet, item.gateway);
                    List<string> codes = harness.ActiveErrorCodes();
                    expectedCount++;
                    Assert.That(codes.Count, Is.EqualTo(expectedCount),
                        "每类明确 IP 错误只应计一次：" + item.expected);
                    Assert.That(codes[codes.Count - 1], Is.EqualTo(item.expected));
                }

                harness.SubmitIpWithMissingFields();
                List<string> finalCodes = harness.ActiveErrorCodes();
                expectedCount++;
                Assert.That(finalCodes.Count, Is.EqualTo(expectedCount));
                Assert.That(finalCodes[finalCodes.Count - 1], Is.EqualTo(M02TrainingErrorCodes.IpInputMissing));
                Assert.That(harness.controller.LastRecord, Is.Null, "仅校验拒绝，不应提交尝试。");
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void IncompleteRequiredStepsCannotContinueAndSecondAttemptStartsCleanAfterFullReset()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-RESET"), Is.True);
                harness.MarkAllRequiredCompletedExcept(26);
                harness.ClickCompletion();

                Assert.That(harness.controller.LastRecord, Is.Not.Null);
                Assert.That(harness.controller.LastRecord.requiredStepsCompleted, Is.False,
                    "最后一个安装步骤未完成时不能判定整项 M02 完成。");
                Assert.That(harness.controller.LastRecord.decision.action, Is.EqualTo(TrainingAction.Repeat));
                Assert.That(harness.controller.LastRecord.decision.action, Is.Not.EqualTo(TrainingAction.Continue));
                Assert.That(harness.completionStep.OriginalFlowForwarded, Is.False,
                    "未执行训练安排前不得推进原 M02 流程。");

                // Put dirty runtime state in place before requesting a retry.
                harness.usbObject.SetActive(true);
                harness.usbObject.transform.position = new Vector3(7f, 8f, 9f);
                harness.SubmitValidation(M02InputValidationMode.PasswordPair, "Abcd123!", "Abcd123?");
                harness.SubmitIp("192.168.1.10", "255.255.255.0", "192.168.2.1");
                SetPrivateField(harness.bootstrap, "ipPageIndex", 2);
                SetPrivateField(harness.bootstrap, "visiblePageName", "YouXian10");
                harness.firstTopic.stepIndex = 4;
                harness.firstTopic.isSubmit = true;
                harness.firstTopic.steps = new List<string> { "old" };

                Assert.That(harness.adapter.TryApplyDecision(), Is.True);
                Assert.That(harness.controller.HasActiveAttempt, Is.True);
                Assert.That(harness.controller.CurrentAttempt, Is.EqualTo(2));
                Assert.That(harness.node.LoadChildCalls, Is.EqualTo(1), "重练前必须显式重新加载 M02 首题。");
                Assert.That(harness.node.activeChild, Is.SameAs(harness.firstTopic));

                // Full reset state must be clean for the second attempt.
                Assert.That(harness.node.activeChild.datas.name, Is.EqualTo("00介绍视频"));
                Assert.That(harness.firstTopic.stepIndex, Is.Zero);
                Assert.That(harness.firstTopic.isSubmit, Is.False);
                Assert.That(harness.firstTopic.haveScore, Is.Zero);
                Assert.That(harness.firstTopic.errorNum, Is.Zero);
                Assert.That(harness.firstTopic.trigger, Is.False);
                Assert.That(harness.firstTopic.steps == null ? 0 : harness.firstTopic.steps.Count, Is.Zero);

                Assert.That(harness.usbStep.WasCompletedByUser, Is.False);
                Assert.That(harness.usbStep.state, Is.EqualTo(FinishState.未完成));
                Assert.That(harness.usbObject.activeSelf, Is.False, "重置后 U盘必须恢复隐藏。");
                Assert.That(Vector3.Distance(harness.usbObject.transform.position, harness.usbStartPosition),
                    Is.LessThan(0.001f), "重置后 U盘必须回到初始位置。");
                for (int index = 0; index < harness.installReporters.Count; index++)
                {
                    TexCore_InteracterBase reporter = harness.installReporters[index];
                    ITexCoreUserCompletionStatus status = (ITexCoreUserCompletionStatus)reporter;
                    Assert.That(status.WasCompletedByUser, Is.False, "安装步骤 " + (index + 1) + " 完成标记未清空。");
                    Assert.That(reporter.state, Is.EqualTo(FinishState.未完成),
                        "安装步骤 " + (index + 1) + " 状态未复归未完成。");
                }

                Assert.That(harness.ipStep.WasCompletedByUser, Is.False);
                Assert.That(harness.ipStep.state, Is.EqualTo(FinishState.未完成));
                Assert.That(harness.ipStep.InputValuesAreEmpty, Is.True);
                Assert.That(harness.ipAddress.text, Is.Empty);
                Assert.That(harness.ipSubnet.text, Is.Empty);
                Assert.That(harness.ipGateway.text, Is.Empty);
                Assert.That(GetPrivateField(harness.bootstrap, "ipPageIndex"), Is.EqualTo(0));
                Assert.That(GetPrivateField(harness.bootstrap, "visiblePageName"), Is.Null);

                foreach (TexCore_M02InputValidationStep validation in harness.validationByMode.Values)
                {
                    Assert.That(validation.WasCompletedByUser, Is.False);
                    Assert.That(validation.state, Is.EqualTo(FinishState.未完成));
                    Assert.That(validation.InputValuesAreEmpty, Is.True);
                    Assert.That(validation.ValidationMessage, Is.Null);
                }

                Assert.That(harness.completionStep.WasCompletedByUser, Is.False);
                Assert.That(harness.completionStep.state, Is.EqualTo(FinishState.未完成));

                // Second attempt must be fully operable without leftover state.
                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                AttemptRecord second = harness.controller.LastRecord;
                Assert.That(second.attemptNumber, Is.EqualTo(2));
                Assert.That(second.requiredStepsCompleted, Is.True);
                Assert.That(second.decision.state, Is.EqualTo(LearningState.Basic));
                Assert.That(second.decision.action, Is.EqualTo(TrainingAction.Repeat));
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void FullCleanFlowSecondAttemptProficientAndContinueUsesOriginalFlow()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            GameObject continuedObject = null;
            try
            {
                TexCore_BusinessManager.ClickInterceptor = (obj, sceneName) =>
                {
                    continuedObject = obj;
                    return true;
                };
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-FLOW"), Is.True);

                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                AttemptRecord first = harness.controller.LastRecord;
                Assert.That(first.requiredStepsCompleted, Is.True);
                Assert.That(first.errorTrackingAvailable, Is.True);
                Assert.That(first.errorCodes, Is.Empty);
                Assert.That(first.decision.state, Is.EqualTo(LearningState.Basic));
                Assert.That(first.decision.action, Is.EqualTo(TrainingAction.Repeat));
                Assert.That(harness.completionStep.IsHoldingForTraining, Is.True);
                Assert.That(harness.completionStep.OriginalFlowForwarded, Is.False,
                    "结果保存后必须停留在训练结果页，不能自动进入后续模块。");
                Assert.That(continuedObject, Is.Null);

                Assert.That(harness.adapter.TryApplyDecision(), Is.True);
                Assert.That(harness.controller.HasActiveAttempt, Is.True);
                Assert.That(harness.controller.CurrentAttempt, Is.EqualTo(2));

                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                AttemptRecord second = harness.controller.LastRecord;
                Assert.That(second.attemptNumber, Is.EqualTo(2));
                Assert.That(second.requiredStepsCompleted, Is.True);
                Assert.That(second.decision.state, Is.EqualTo(LearningState.Proficient));
                Assert.That(second.decision.action, Is.EqualTo(TrainingAction.Continue));
                Assert.That(harness.completionStep.OriginalFlowForwarded, Is.False);

                int loadChildBeforeContinue = harness.node.LoadChildCalls;
                Assert.That(harness.adapter.TryApplyDecision(), Is.True);
                Assert.That(continuedObject, Is.Not.Null,
                    "只有判定允许继续且必要步骤完整时，才把完成步骤交回原 M02 流程。");
                Assert.That(continuedObject, Is.EqualTo(harness.completionButtonObject));
                Assert.That(harness.completionStep.OriginalFlowForwarded, Is.True);
                Assert.That(harness.adapter.IsContinueForwarded, Is.True);
                Assert.That(harness.node.LoadChildCalls, Is.EqualTo(loadChildBeforeContinue),
                    "继续进入后续教学不应触发整项重练重置。");
            }
            finally
            {
                TexCore_BusinessManager.ClickInterceptor = null;
                harness.Dispose();
            }
        }

        [Test]
        public void ResetFailureStopsAutoRetryAndMarksTeacherHandling()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-FAIL"), Is.True);
                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                Assert.That(harness.controller.LastRecord.decision.action, Is.EqualTo(TrainingAction.Repeat));

                harness.node.FailLoadChild = true;
                Assert.That(harness.adapter.TryApplyDecision(), Is.False);
                Assert.That(harness.adapter.IsResetFailed, Is.True);
                Assert.That(harness.adapter.IsTeacherReviewPending, Is.True);
                Assert.That(harness.adapter.ActionError, Does.Contain("重置失败"));
                Assert.That(harness.adapter.ActionError, Does.Contain("教师处理"));
                Assert.That(harness.controller.HasActiveAttempt, Is.False,
                    "重置失败后不得调用 BeginNextAttempt。");
                Assert.That(harness.controller.CurrentAttempt, Is.EqualTo(1));
                Assert.That(harness.node.LoadChildCalls, Is.EqualTo(1));
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void SaveFailureBlocksArrangementInAdapterUntilRetrySaveSucceeds()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-SAVE"), Is.True);
                string blocked = Path.Combine(harness.tempDirectory, "blocked-records");
                File.WriteAllText(blocked, "not a directory");
                SetPrivateField(harness.controller, "store", new LocalTrainingStore(blocked));

                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                Assert.That(harness.controller.LastRecord, Is.Not.Null);
                Assert.That(harness.controller.HasUnsavedRecord, Is.True);
                int loadCallsBefore = harness.node.LoadChildCalls;
                Assert.That(harness.adapter.TryApplyDecision(), Is.False);
                Assert.That(harness.adapter.ActionError, Does.Contain("保存失败"));
                Assert.That(harness.node.LoadChildCalls, Is.EqualTo(loadCallsBefore),
                    "保存失败时不能执行重置或开始下一次尝试。");
                Assert.That(harness.controller.HasActiveAttempt, Is.False);

                File.Delete(blocked);
                Assert.That(harness.adapter.TryRetrySave(), Is.True);
                Assert.That(harness.controller.HasUnsavedRecord, Is.False);
                Assert.That(harness.controller.LastRecord.decision.action, Is.EqualTo(TrainingAction.Repeat));
                Assert.That(harness.adapter.TryApplyDecision(), Is.True);
                Assert.That(harness.controller.HasActiveAttempt, Is.True);
                Assert.That(harness.controller.CurrentAttempt, Is.EqualTo(2));
                Assert.That(harness.node.LoadChildCalls, Is.EqualTo(loadCallsBefore + 1));
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void IncompleteErrorHookCoverageKeepsResultPendingReview()
        {
            M02TrainingHarness harness = new M02TrainingHarness(false);
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.IsErrorTrackingCoverageComplete, Is.False);
                Assert.That(harness.adapter.SubscribedValidationHookCount, Is.EqualTo(2));
                Assert.That(harness.controller.errorTrackingAvailable, Is.False);

                Assert.That(harness.adapter.TrySubmitStudentId("S-PENDING"), Is.True);
                Assert.That(harness.controller.errorTrackingAvailable, Is.False,
                    "错误入口未全覆盖时不得启用完整错误采集标记。");

                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                AttemptRecord record = harness.controller.LastRecord;
                Assert.That(record.requiredStepsCompleted, Is.True);
                Assert.That(record.errorTrackingAvailable, Is.False);
                Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview));
                Assert.That(record.decision.action, Is.Not.EqualTo(TrainingAction.Continue));
                Assert.That(record.decision.reason, Does.Contain("待核实").Or.Contain("不能把没有记录当作没有错误"));
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void RecordsRemainReadableAfterRestartAndCsvExportFromAdapter()
        {
            M02TrainingHarness harness = new M02TrainingHarness();
            try
            {
                harness.adapter.RefreshNow();
                Assert.That(harness.adapter.TrySubmitStudentId("S-CSV"), Is.True);
                harness.MarkAllRequiredCompleted();
                harness.ClickCompletion();
                Assert.That(harness.controller.LastRecord, Is.Not.Null);

                string path = harness.adapter.ExportRecordsCsv();
                Assert.That(path, Is.Not.Null.And.Not.Empty);
                Assert.That(File.Exists(path), Is.True);
                Assert.That(harness.adapter.RecordsExportMessage, Does.Contain(path));
                string csvText = File.ReadAllText(path);
                Assert.That(csvText, Does.Contain("S-CSV"));
                Assert.That(csvText, Does.Contain(M02TrainingContract.TaskId));

                LocalTrainingStore reopened = new LocalTrainingStore(harness.tempDirectory);
                List<AttemptRecord> records = reopened.LoadAll();
                Assert.That(records.Count, Is.EqualTo(1));
                Assert.That(records[0].studentId, Is.EqualTo("S-CSV"));
                Assert.That(records[0].taskId, Is.EqualTo(M02TrainingContract.TaskId));
                Assert.That(records[0].decision.action, Is.EqualTo(TrainingAction.Repeat));
            }
            finally
            {
                harness.Dispose();
            }
        }

        private sealed class ValidationCase
        {
            public readonly M02InputValidationMode mode;
            public readonly string first;
            public readonly string second;
            public readonly string expected;

            public ValidationCase(M02InputValidationMode mode, string first, string second, string expected)
            {
                this.mode = mode;
                this.first = first;
                this.second = second;
                this.expected = expected;
            }
        }

        private sealed class IpCase
        {
            public readonly string address;
            public readonly string subnet;
            public readonly string gateway;
            public readonly string expected;

            public IpCase(string address, string subnet, string gateway, string expected)
            {
                this.address = address;
                this.subnet = subnet;
                this.gateway = gateway;
                this.expected = expected;
            }
        }

        private sealed class FakeNodePanel : NodePanelBase
        {
            public int LoadChildCalls;
            public PanelTopicBase firstTopic;
            public PanelTopicBase completionTopic;
            public bool FailLoadChild;

            public override void OnEnable()
            {
            }

            public override void LoadChild(string childData)
            {
                LoadChildCalls++;
                if (FailLoadChild) throw new InvalidOperationException("模拟 M02 首题加载失败。");
                if (firstTopic == null || firstTopic.datas == null || firstTopic.datas.name != childData)
                {
                    throw new InvalidOperationException("未知题目：" + childData);
                }

                firstTopic.stepIndex = 0;
                firstTopic.haveScore = 0;
                firstTopic.errorNum = 0;
                firstTopic.trigger = false;
                firstTopic.isSubmit = false;
                firstTopic.operater = null;
                if (firstTopic.steps != null) firstTopic.steps.Clear();
                activeChild = firstTopic;
                firstTopic.gameObject.SetActive(true);
                if (completionTopic != null) completionTopic.gameObject.SetActive(false);
            }
        }

        private sealed class M02TrainingHarness : IDisposable
        {
            public readonly string tempDirectory;
            public readonly FakeNodePanel node;
            public readonly PanelTopicBase firstTopic;
            public readonly PanelTopicBase completionTopic;
            public readonly TexCore_M02ServerInstallBootstrap bootstrap;
            public readonly AdaptiveTrainingController controller;
            public readonly M02AdaptiveTrainingAdapter adapter;
            public readonly TrainingPolicyAsset policyAsset;
            public readonly GameObject usbObject;
            public readonly TexCore_OrderedPlacementStep usbStep;
            public readonly Vector3 usbStartPosition = new Vector3(1f, 2f, 3f);
            public TexCore_M02IpConfigurationStep ipStep;
            public InputField ipAddress;
            public InputField ipSubnet;
            public InputField ipGateway;
            public PressableButton ipButton;
            public TexCore_M02TrainingCompletionStep completionStep;
            public PressableButton completionButton;
            public GameObject completionButtonObject;
            public readonly List<TexCore_InteracterBase> installReporters =
                new List<TexCore_InteracterBase>();
            public readonly Dictionary<M02InputValidationMode, TexCore_M02InputValidationStep> validationByMode =
                new Dictionary<M02InputValidationMode, TexCore_M02InputValidationStep>();
            public readonly Dictionary<M02InputValidationMode, InputField[]> fieldsByMode =
                new Dictionary<M02InputValidationMode, InputField[]>();

            private readonly List<UnityEngine.Object> created = new List<UnityEngine.Object>();
            private readonly List<GameObject> rootObjects = new List<GameObject>();
            private GameObject modelRoot;
            private GameObject uiRoot;
            private GameObject completedState;
            private GameObject usbBackpackPanel;
            private GameObject pageRoot;
            private GameObject adapterObject;
            private GameObject controllerObject;
            private GameObject bootstrapObject;

            public M02TrainingHarness(bool includeAllValidationHooks = true)
            {
                tempDirectory = Path.Combine(Path.GetTempPath(), "MRAdaptiveTrainingTests",
                    Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirectory);

                GameObject nodeObject = NewRoot("M02NodeTest");
                node = nodeObject.AddComponent<FakeNodePanel>();
                node.datas = new TexCore_DataClass
                {
                    name = M02TrainingContract.NodeName,
                    childData = new List<TexCore_DataClass>
                    {
                        new TexCore_DataClass { name = "00介绍视频" },
                        new TexCore_DataClass { name = "02U盘启动盘插入" },
                        new TexCore_DataClass { name = "03系统安装操作" },
                        new TexCore_DataClass { name = "04设置正确IP" },
                        new TexCore_DataClass { name = "05完成整个模块" }
                    }
                };
                node.childTopics = new List<PanelTopicBase>();

                GameObject firstTopicObject = NewRoot("FirstTopicTest");
                firstTopicObject.SetActive(false);
                firstTopic = firstTopicObject.AddComponent<PanelTopicBase>();
                firstTopic.datas = new TexCore_DataClass { name = "00介绍视频" };
                firstTopic.steps = new List<string>();
                node.childTopics.Add(firstTopic);

                GameObject completionTopicObject = NewRoot("CompletionTopicTest");
                completionTopicObject.SetActive(false);
                completionTopic = completionTopicObject.AddComponent<PanelTopicBase>();
                completionTopic.datas = new TexCore_DataClass { name = "05完成整个模块" };
                completionTopic.steps = new List<string>();
                node.childTopics.Add(completionTopic);
                node.firstTopic = firstTopic;
                node.completionTopic = completionTopic;
                node.activeChild = firstTopic;

                modelRoot = NewRoot("M02ModelRoot");
                uiRoot = NewRoot("M02UiRoot");
                pageRoot = NewRoot("M02PageRoot");
                pageRoot.SetActive(false);
                completedState = NewRoot("M02CompletedState");
                usbBackpackPanel = NewRoot("M02BackpackPanel");
                GameObject usbCollider = NewRoot("M02UsbCollider");

                usbObject = NewRoot("UPan");
                usbObject.SetActive(false);
                usbObject.transform.position = usbStartPosition;
                usbStep = usbObject.AddComponent<TexCore_OrderedPlacementStep>();
                usbStep.ConfigureSource(usbObject);

                BuildInstallReporters(includeAllValidationHooks);
                BuildIpStep();
                BuildCompletionStep();

                bootstrapObject = NewRoot("M02BootstrapTest");
                bootstrapObject.SetActive(false);
                bootstrap = bootstrapObject.AddComponent<TexCore_M02ServerInstallBootstrap>();
                SetPrivateField(bootstrap, "configured", true);
                SetPrivateField(bootstrap, "nodeRoot", modelRoot.transform);
                SetPrivateField(bootstrap, "modelRoot", modelRoot.transform);
                SetPrivateField(bootstrap, "uiRoot", uiRoot.transform);
                SetPrivateField(bootstrap, "usb", usbObject.transform);
                SetPrivateField(bootstrap, "usbCollider", usbCollider.transform);
                SetPrivateField(bootstrap, "completedState", completedState.transform);
                SetPrivateField(bootstrap, "usbBackpackPanel", usbBackpackPanel);
                SetPrivateField(bootstrap, "usbStep", usbStep);
                SetPrivateField(bootstrap, "ipStep", ipStep);
                SetPrivateField(bootstrap, "completionStep", completionStep);
                SetPrivateField(bootstrap, "installReporters", installReporters);

                controllerObject = NewRoot("M02ControllerTest");
                controllerObject.SetActive(false);
                controller = controllerObject.AddComponent<AdaptiveTrainingController>();
                policyAsset = ScriptableObject.CreateInstance<TrainingPolicyAsset>();
                policyAsset.rules = new TrainingPolicy();
                created.Add(policyAsset);
                controller.policy = policyAsset;
                controller.taskId = M02TrainingContract.TaskId;
                controller.useDemoStorage = false;
                SetPrivateField(controller, "store", new LocalTrainingStore(tempDirectory));

                adapterObject = NewRoot("M02AdapterTest");
                adapterObject.SetActive(false);
                adapter = adapterObject.AddComponent<M02AdaptiveTrainingAdapter>();
                adapter.controller = controller;
                adapter.bootstrap = bootstrap;
            }

            public void SubmitValidation(M02InputValidationMode mode, string first, string second)
            {
                TexCore_M02InputValidationStep step = validationByMode[mode];
                InputField[] fields = fieldsByMode[mode];
                step.UnderWay();
                fields[0].text = first ?? string.Empty;
                fields[1].text = second ?? string.Empty;
                InvokePrivate(step, "Submit");
            }

            public void SubmitIp(string address, string subnet, string gateway)
            {
                ipStep.UnderWay();
                ipAddress.text = address ?? string.Empty;
                ipSubnet.text = subnet ?? string.Empty;
                ipGateway.text = gateway ?? string.Empty;
                InvokePrivate(ipStep, "Submit");
            }

            public void SubmitIpWithMissingFields()
            {
                ipStep.UnderWay();
                SetPrivateField(ipStep, "address", null);
                SetPrivateField(ipStep, "subnetMask", null);
                SetPrivateField(ipStep, "gateway", null);
                try
                {
                    InvokePrivate(ipStep, "Submit");
                }
                finally
                {
                    SetPrivateField(ipStep, "address", ipAddress);
                    SetPrivateField(ipStep, "subnetMask", ipSubnet);
                    SetPrivateField(ipStep, "gateway", ipGateway);
                }
            }

            public void MarkAllRequiredCompleted()
            {
                MarkAllRequiredCompletedExcept(-1);
            }

            public void MarkAllRequiredCompletedExcept(int skipInstallIndex)
            {
                SetPrivateField(usbStep, "userCompleted", true);
                for (int index = 0; index < installReporters.Count; index++)
                {
                    if (index == skipInstallIndex) continue;
                    SetPrivateField(installReporters[index], "userCompleted", true);
                }

                SetPrivateField(ipStep, "userCompleted", true);
            }

            public void ClickCompletion()
            {
                node.activeChild = completionTopic;
                completionStep.UnderWay();
                completionButton.OnClicked.Invoke();
            }

            public List<string> ActiveErrorCodes()
            {
                TrainingSession session = (TrainingSession)GetPrivateField(controller, "session");
                Assert.That(session, Is.Not.Null);
                Assert.That(session.ActiveAttempt, Is.Not.Null);
                return session.ActiveAttempt.errorCodes;
            }

            public void SetPrivateFieldPublic(object target, string name, object value)
            {
                SetPrivateField(target, name, value);
            }

            public void Dispose()
            {
                if (controller != null && controller.HasActiveAttempt)
                {
                    controller.AbortTraining("测试清理");
                }

                if (adapterObject != null) UnityEngine.Object.DestroyImmediate(adapterObject);
                if (controllerObject != null) UnityEngine.Object.DestroyImmediate(controllerObject);
                if (bootstrapObject != null) UnityEngine.Object.DestroyImmediate(bootstrapObject);
                for (int index = rootObjects.Count - 1; index >= 0; index--)
                {
                    if (rootObjects[index] != null) UnityEngine.Object.DestroyImmediate(rootObjects[index]);
                }

                for (int index = created.Count - 1; index >= 0; index--)
                {
                    if (created[index] != null) UnityEngine.Object.DestroyImmediate(created[index]);
                }

                try
                {
                    if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
                }
                catch (IOException)
                {
                }
            }

            private void BuildInstallReporters(bool includeAllValidationHooks)
            {
                // Mirrors the bootstrap's three input-validation step indexes:
                // 13 = RootPasswordPair, 23 = UserIdentityPair, 24 = PasswordPair.
                Dictionary<int, M02InputValidationMode> validationIndexes =
                    new Dictionary<int, M02InputValidationMode>
                    {
                        { 13, M02InputValidationMode.RootPasswordPair },
                        { 23, M02InputValidationMode.UserIdentityPair },
                        { 24, M02InputValidationMode.PasswordPair }
                    };

                for (int index = 0; index < 27; index++)
                {
                    if (validationIndexes.TryGetValue(index, out M02InputValidationMode mode) &&
                        (includeAllValidationHooks || mode != M02InputValidationMode.RootPasswordPair))
                    {
                        GameObject wrapper = NewInactiveChild(pageRoot, "ValidationStep" + index);
                        GameObject buttonObject = NewInactiveChild(wrapper, "StepButton" + index);
                        PressableButton button = buttonObject.AddComponent<PressableButton>();
                        InputField first = NewInputField(wrapper, "FieldA" + index);
                        InputField second = NewInputField(wrapper, "FieldB" + index);
                        TexCore_M02InputValidationStep step =
                            buttonObject.AddComponent<TexCore_M02InputValidationStep>();
                        step.Configure(button, new[] { first, second }, mode, wrapper.transform);
                        installReporters.Add(step);
                        validationByMode[mode] = step;
                        fieldsByMode[mode] = new[] { first, second };
                    }
                    else
                    {
                        GameObject wrapper = NewInactiveChild(pageRoot, "InstallStep" + index);
                        GameObject buttonObject = NewInactiveChild(wrapper, "StepButton" + index);
                        PressableButton button = buttonObject.AddComponent<PressableButton>();
                        buttonObject.SetActive(true);
                        TexCore_ClickObjectStep step = buttonObject.AddComponent<TexCore_ClickObjectStep>();
                        step.Configure(false, true, false, false);
                        step.ConfigureSource(buttonObject);
                        buttonObject.SetActive(false);
                        installReporters.Add(step);
                    }
                }
            }

            private void BuildIpStep()
            {
                GameObject wrapper = NewInactiveChild(pageRoot, "IpPage");
                GameObject buttonObject = NewInactiveChild(wrapper, "IpApplyButton");
                ipButton = buttonObject.AddComponent<PressableButton>();
                ipAddress = NewInputField(wrapper, "IpAddress");
                ipSubnet = NewInputField(wrapper, "IpSubnetMask");
                ipGateway = NewInputField(wrapper, "IpGateway");
                ipStep = buttonObject.AddComponent<TexCore_M02IpConfigurationStep>();
                ipStep.Configure(ipAddress, ipSubnet, ipGateway, ipButton);
            }

            private void BuildCompletionStep()
            {
                completionButtonObject = NewRoot("M02CompletionButton");
                completionButtonObject.SetActive(false);
                completionButton = completionButtonObject.AddComponent<PressableButton>();
                completionStep = completionButtonObject.AddComponent<TexCore_M02TrainingCompletionStep>();
                completionStep.Configure(completionButton, null);
                completionButtonObject.name = "M02_Complete_Close";
            }

            private InputField NewInputField(GameObject parent, string name)
            {
                GameObject fieldObject = new GameObject(name, typeof(RectTransform));
                fieldObject.transform.SetParent(parent.transform, false);
                fieldObject.SetActive(false);
                return fieldObject.AddComponent<InputField>();
            }

            private GameObject NewRoot(string name)
            {
                GameObject go = new GameObject(name);
                rootObjects.Add(go);
                return go;
            }

            private GameObject NewInactiveChild(GameObject parent, string name)
            {
                GameObject go = new GameObject(name);
                go.transform.SetParent(parent.transform, false);
                go.SetActive(false);
                return go;
            }
        }

        private static void WithScene(string scenePath, Action<Scene> verify)
        {
            Scene scene = SceneManager.GetSceneByPath(scenePath);
            bool closeAfterTest = !scene.IsValid() || !scene.isLoaded;
            if (closeAfterTest)
            {
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            }

            try
            {
                verify(scene);
            }
            finally
            {
                if (closeAfterTest && scene.IsValid() && scene.isLoaded)
                {
                    EditorSceneManager.CloseScene(scene, true);
                }
            }
        }

        private static T FindSceneComponent<T>(Scene scene) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                T component = root.GetComponentInChildren<T>(true);
                if (component != null) return component;
            }

            return null;
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FieldInfo field = FindField(target.GetType(), name);
            Assert.That(field, Is.Not.Null, "Missing field: " + name);
            field.SetValue(target, value);
        }

        private static object GetPrivateField(object target, string name)
        {
            FieldInfo field = FindField(target.GetType(), name);
            Assert.That(field, Is.Not.Null, "Missing field: " + name);
            return field.GetValue(target);
        }

        private static FieldInfo FindField(Type type, string name)
        {
            while (type != null)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null) return field;
                type = type.BaseType;
            }

            return null;
        }

        private static void InvokePrivate(object target, string name)
        {
            MethodInfo method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, "Missing method: " + name);
            method.Invoke(target, null);
        }
    }
}
