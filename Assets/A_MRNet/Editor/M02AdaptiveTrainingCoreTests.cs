using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace MRAdaptiveTraining.Tests
{
    [TestFixture]
    public sealed class M02AdaptiveTrainingCoreTests
    {
        private readonly List<UnityEngine.Object> createdObjects = new List<UnityEngine.Object>();
        private readonly List<string> temporaryDirectories = new List<string>();

        [TearDown]
        public void TearDown()
        {
            for (int index = createdObjects.Count - 1; index >= 0; index--)
            {
                if (createdObjects[index] != null) UnityEngine.Object.DestroyImmediate(createdObjects[index]);
            }

            createdObjects.Clear();
            for (int index = 0; index < temporaryDirectories.Count; index++)
            {
                try
                {
                    if (Directory.Exists(temporaryDirectories[index]))
                    {
                        Directory.Delete(temporaryDirectories[index], true);
                    }
                }
                catch (IOException)
                {
                    // Best-effort cleanup only; a locked temp folder must not fail the suite.
                }
            }

            temporaryDirectories.Clear();
        }

        [Test]
        public void DefaultPolicyMatchesDemoInitialValuesAndNeedsTeacherConfirmation()
        {
            TrainingPolicy policy = new TrainingPolicy();
            Assert.That(policy.policyVersion, Is.EqualTo("demo-v1"));
            Assert.That(policy.baselineOptionalRepeats, Is.EqualTo(2));
            Assert.That(policy.minimumOptionalRepeats, Is.EqualTo(0));
            Assert.That(policy.maximumAdditionalRepeats, Is.EqualTo(2));
            Assert.That(policy.maximumTotalAttempts, Is.EqualTo(5));
            Assert.That(policy.cleanAttemptsForMastery, Is.EqualTo(2));
            Assert.That(policy.errorsForNeedsPractice, Is.EqualTo(2));
            Assert.That(policy.teacherConfirmedForTask, Is.False);
            Assert.That(policy.Validate(), Is.Null);
            string notice = TrainingLabels.PolicyNotice(policy);
            Assert.That(notice, Does.Contain("演示配置"));
            Assert.That(notice, Does.Contain("需教师针对 M02 确认"));
        }

        [Test]
        public void ProficientOnlyAfterTwoReliableCleanAttemptsAndContinue()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S001");
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord first = session.CompleteAttempt(true, 42, DateTime.UtcNow);
            Assert.That(first.decision.state, Is.EqualTo(LearningState.Basic));
            Assert.That(first.decision.action, Is.EqualTo(TrainingAction.Repeat));
            Assert.That(first.decision.plannedTotalAttempts, Is.EqualTo(3));
            Assert.That(session.IsClosed, Is.False);

            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord second = session.CompleteAttempt(true, 12, DateTime.UtcNow);
            Assert.That(second.decision.state, Is.EqualTo(LearningState.Proficient));
            Assert.That(second.decision.action, Is.EqualTo(TrainingAction.Continue));
            Assert.That(session.IsClosed, Is.True);
        }

        [Test]
        public void NeedsPracticeExtendsRepeatsToCapThenTeacherReview()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S002");
            List<TrainingAction> actions = new List<TrainingAction>();
            List<int> totals = new List<int>();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                session.BeginAttempt(true, DateTime.UtcNow);
                session.ReportError("m02_password_empty");
                session.ReportError("m02_ip_address_format");
                AttemptRecord record = session.CompleteAttempt(true, 20, DateTime.UtcNow);
                Assert.That(record.decision.state, Is.EqualTo(LearningState.NeedsPractice));
                actions.Add(record.decision.action);
                totals.Add(record.decision.plannedTotalAttempts);
            }

            Assert.That(actions, Is.EqualTo(new[]
            {
                TrainingAction.Repeat, TrainingAction.Repeat, TrainingAction.Repeat,
                TrainingAction.Repeat, TrainingAction.TeacherReview
            }));
            Assert.That(totals, Is.EqualTo(new[] { 3, 3, 4, 5, 5 }));
            Assert.That(session.IsClosed, Is.True);
            Assert.That(session.CompletedAttempts, Is.EqualTo(5));
        }

        [Test]
        public void IncompleteRequiredStepsNeverContinueEvenWhenClean()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S003");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                session.BeginAttempt(true, DateTime.UtcNow);
                AttemptRecord record = session.CompleteAttempt(false, 20, DateTime.UtcNow);
                Assert.That(record.requiredStepsCompleted, Is.False);
                Assert.That(record.decision.state, Is.EqualTo(LearningState.NeedsPractice));
                Assert.That(record.decision.action, Is.Not.EqualTo(TrainingAction.Continue));
                Assert.That(record.decision.reason, Does.Contain("必要步骤未全部完成"));
                if (attempt == 4)
                {
                    Assert.That(record.decision.action, Is.EqualTo(TrainingAction.TeacherReview));
                }
                else
                {
                    Assert.That(record.decision.action, Is.EqualTo(TrainingAction.Repeat));
                }
            }

            Assert.That(session.IsClosed, Is.True);
        }

        [Test]
        public void IncompleteErrorTrackingStaysPendingReviewAndNeverContinue()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S004");
            for (int attempt = 0; attempt < 3; attempt++)
            {
                session.BeginAttempt(false, DateTime.UtcNow);
                AttemptRecord record = session.CompleteAttempt(true, 15, DateTime.UtcNow);
                Assert.That(record.errorTrackingAvailable, Is.False);
                Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview));
                Assert.That(record.decision.action, Is.Not.EqualTo(TrainingAction.Continue));
                Assert.That(record.decision.reason, Does.Contain("不能把没有记录当作没有错误"));
                if (attempt == 2)
                {
                    Assert.That(record.decision.action, Is.EqualTo(TrainingAction.TeacherReview));
                }
            }

            Assert.That(session.IsClosed, Is.True);
        }

        [Test]
        public void InteractionIssueIsNotLearningErrorButKeepsPendingReview()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S005");
            session.BeginAttempt(true, DateTime.UtcNow);
            session.ReportInteractionIssue("application_paused");
            AttemptRecord record = session.CompleteAttempt(true, 15, DateTime.UtcNow);
            Assert.That(record.errorCodes, Is.Empty);
            Assert.That(record.interactionIssues, Is.EqualTo(new[] { "application_paused" }));
            Assert.That(record.telemetryReliable, Is.False);
            Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview));
            Assert.That(record.decision.action, Is.EqualTo(TrainingAction.Repeat));
        }

        [Test]
        public void PendingAttemptBreaksCleanMasteryStreak()
        {
            TrainingSession session = NewSession(new TrainingPolicy { baselineOptionalRepeats = 3 }, "S006");
            session.BeginAttempt(true, DateTime.UtcNow);
            session.CompleteAttempt(true, 10, DateTime.UtcNow); // Basic, clean streak 1

            session.BeginAttempt(false, DateTime.UtcNow);       // PendingReview, breaks streak
            Assert.That(session.CompleteAttempt(true, 10, DateTime.UtcNow).decision.state,
                Is.EqualTo(LearningState.PendingReview));

            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord third = session.CompleteAttempt(true, 10, DateTime.UtcNow);
            Assert.That(third.decision.state, Is.EqualTo(LearningState.Basic),
                "待核实尝试不能把连续可靠无错计数累计到熟练。");
            Assert.That(third.decision.action, Is.EqualTo(TrainingAction.Repeat));
        }

        [Test]
        public void InvalidDurationIsDataAnomalyNotLearningError()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S007");
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord record = session.CompleteAttempt(true, double.NaN, DateTime.UtcNow);
            Assert.That(record.durationSeconds, Is.EqualTo(0));
            Assert.That(record.interactionIssues, Does.Contain("invalid_duration"));
            Assert.That(record.errorCodes, Is.Empty);
            Assert.That(record.telemetryReliable, Is.False);
            Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview));
        }

        [Test]
        public void OverlappingAndDuplicateAttemptsAreRejected()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S008");
            session.BeginAttempt(true, DateTime.UtcNow);
            Assert.Throws<InvalidOperationException>(() => session.BeginAttempt(true, DateTime.UtcNow));
            session.CompleteAttempt(true, 10, DateTime.UtcNow);
            Assert.Throws<InvalidOperationException>(() => session.CompleteAttempt(true, 10, DateTime.UtcNow));
        }

        [Test]
        public void AbortIsInterruptionNotLearningError()
        {
            TrainingSession session = NewSession(new TrainingPolicy(), "S009");
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord record = session.AbortAttempt("离开模块", 5, DateTime.UtcNow);
            Assert.That(record.interrupted, Is.True);
            Assert.That(record.interruptionReason, Is.EqualTo("离开模块"));
            Assert.That(record.errorCodes, Is.Empty);
            Assert.That(record.telemetryReliable, Is.False);
            Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview));
            Assert.That(record.decision.action, Is.EqualTo(TrainingAction.TeacherReview));
            Assert.That(session.IsClosed, Is.True);
            Assert.Throws<InvalidOperationException>(() => session.BeginAttempt(true, DateTime.UtcNow));
        }

        [Test]
        public void InvalidPolicyAndSnapshotIsolation()
        {
            TrainingPolicy invalid = new TrainingPolicy { minimumOptionalRepeats = 4, baselineOptionalRepeats = 2 };
            Assert.That(invalid.Validate(), Is.Not.Null);
            Assert.Throws<ArgumentException>(() => new TrainingSession("S010", M02TrainingContract.TaskId, invalid, true));

            TrainingPolicy source = new TrainingPolicy();
            TrainingSession session = new TrainingSession("S010", M02TrainingContract.TaskId, source, true);
            source.baselineOptionalRepeats = 99;
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord record = session.CompleteAttempt(true, 10, DateTime.UtcNow);
            Assert.That(record.policySnapshot.baselineOptionalRepeats, Is.EqualTo(2));
            Assert.That(record.decision.plannedTotalAttempts, Is.EqualTo(3));
        }

        [Test]
        public void ZeroBaselineAndZeroAdditionalAllowanceStopGrowth()
        {
            TrainingPolicy rules = new TrainingPolicy
            {
                baselineOptionalRepeats = 0, minimumOptionalRepeats = 0,
                maximumAdditionalRepeats = 0, maximumTotalAttempts = 2
            };
            TrainingSession clean = new TrainingSession("S011", M02TrainingContract.TaskId, rules, true);
            clean.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord cleanRecord = clean.CompleteAttempt(true, 10, DateTime.UtcNow);
            Assert.That(cleanRecord.decision.state, Is.EqualTo(LearningState.Basic));
            Assert.That(cleanRecord.decision.action, Is.EqualTo(TrainingAction.Continue));

            TrainingSession weak = new TrainingSession("S012", M02TrainingContract.TaskId, rules, true);
            weak.BeginAttempt(true, DateTime.UtcNow);
            weak.ReportError("e1");
            weak.ReportError("e2");
            AttemptRecord weakRecord = weak.CompleteAttempt(true, 10, DateTime.UtcNow);
            Assert.That(weakRecord.decision.action, Is.EqualTo(TrainingAction.TeacherReview));
            Assert.That(weak.IsClosed, Is.True);
        }

        [Test]
        public void ExhaustiveDecisionPathsNeverContinueWithoutRequiredReliableData()
        {
            TrainingPolicy rules = new TrainingPolicy();
            const int Clean = 0, Weak = 1, Pending = 2, Incomplete = 3;
            int[] path = new int[5];
            for (int code = 0; code < 1024; code++)
            {
                int value = code;
                for (int index = 0; index < path.Length; index++)
                {
                    path[index] = value % 4;
                    value /= 4;
                }

                TrainingSession session = new TrainingSession("exhaustive", M02TrainingContract.TaskId, rules, true);
                int attempts = 0;
                for (int index = 0; index < path.Length && !session.IsClosed; index++)
                {
                    int outcome = path[index];
                    bool tracking = outcome != Pending;
                    bool required = outcome != Incomplete;
                    session.BeginAttempt(tracking, DateTime.UtcNow);
                    if (outcome == Weak)
                    {
                        session.ReportError("e1");
                        session.ReportError("e2");
                    }

                    AttemptRecord record = session.CompleteAttempt(required, 10, DateTime.UtcNow);
                    attempts++;
                    if (record.decision.action == TrainingAction.Continue)
                    {
                        Assert.That(required, Is.True, "incomplete path cannot continue");
                        Assert.That(tracking, Is.True, "incomplete tracking cannot continue");
                        Assert.That(record.decision.state, Is.EqualTo(LearningState.Proficient)
                            .Or.EqualTo(LearningState.Basic), "continue must be an evaluated learning state");
                        Assert.That(record.telemetryReliable, Is.True);
                    }

                    Assert.That(record.decision.plannedTotalAttempts, Is.LessThanOrEqualTo(rules.maximumTotalAttempts));
                    if (!tracking || !required)
                    {
                        Assert.That(record.decision.state, Is.EqualTo(LearningState.PendingReview)
                            .Or.EqualTo(LearningState.NeedsPractice));
                    }
                    else
                    {
                        Assert.That(record.decision.state, Is.EqualTo(LearningState.Basic)
                            .Or.EqualTo(LearningState.Proficient)
                            .Or.EqualTo(LearningState.NeedsPractice));
                    }
                }

                Assert.That(attempts, Is.LessThanOrEqualTo(rules.maximumTotalAttempts));
            }
        }

        [Test]
        public void ControllerApiFlowPersistsRecordsAndIsReadableAfterRestart()
        {
            string directory = NewTemporaryDirectory();
            AdaptiveTrainingController controller = NewController(directory, out TrainingPolicyAsset asset);
            int repeatEvents = 0, continueEvents = 0, resultEvents = 0;
            controller.onRepeatRequested.AddListener(() => repeatEvents++);
            controller.onContinueRequested.AddListener(() => continueEvents++);
            controller.onResultReady.AddListener(() => resultEvents++);
            controller.errorTrackingAvailable = true;

            Assert.That(controller.BeginTraining("  S100  "), Is.True);
            Assert.That(controller.HasActiveAttempt, Is.True);
            Assert.That(controller.CurrentAttempt, Is.EqualTo(1));
            controller.ReportError("m02_password_empty");
            Assert.That(controller.LastError, Is.Null);
            controller.ReportInteractionIssue("application_paused");
            controller.CompleteAttempt(true);
            Assert.That(controller.HasActiveAttempt, Is.False);
            Assert.That(controller.HasUnsavedRecord, Is.False);
            Assert.That(controller.LastRecord, Is.Not.Null);
            Assert.That(controller.LastRecord.studentId, Is.EqualTo("S100"));
            Assert.That(controller.LastRecord.taskId, Is.EqualTo(M02TrainingContract.TaskId));
            Assert.That(controller.LastRecord.errorCodes, Is.EqualTo(new[] { "m02_password_empty" }));
            Assert.That(controller.LastRecord.isDemo, Is.True);
            Assert.That(controller.LastRecord.decision.state, Is.EqualTo(LearningState.PendingReview));
            Assert.That(resultEvents, Is.EqualTo(1));

            controller.ApplyDecision();
            Assert.That(repeatEvents, Is.EqualTo(1));
            controller.BeginNextAttempt();
            Assert.That(controller.CurrentAttempt, Is.EqualTo(2));
            controller.CompleteAttempt(true);
            controller.ApplyDecision();
            Assert.That(continueEvents + repeatEvents, Is.EqualTo(2));

            // Simulated restart: a fresh controller/store reads the same directory.
            AdaptiveTrainingController restarted = NewController(directory, out TrainingPolicyAsset _);
            List<AttemptRecord> loaded = restarted.LoadRecords();
            Assert.That(loaded.Count, Is.EqualTo(2));
            Assert.That(loaded.Exists(record => record.studentId == "S100"), Is.True);
            Assert.That(loaded.Exists(record => record.taskId == M02TrainingContract.TaskId), Is.True);

            string csv = restarted.ExportCsv();
            Assert.That(File.Exists(csv), Is.True);
            string text = File.ReadAllText(csv);
            Assert.That(text, Does.Contain("学生,任务,训练标识"));
            Assert.That(text, Does.Contain("S100"));
            Assert.That(text, Does.Contain(M02TrainingContract.TaskId));
            Assert.That(text, Does.Contain("演示数据"));
            Assert.That(text, Does.Contain("True"));
            Assert.That(asset.rules.teacherConfirmedForTask, Is.False);
        }

        [Test]
        public void SaveFailureBlocksDecisionUntilRetrySaveSucceeds()
        {
            string root = NewTemporaryDirectory();
            string blockedDirectory = Path.Combine(root, "records");
            File.WriteAllText(blockedDirectory, "not a directory");
            AdaptiveTrainingController controller = NewController(blockedDirectory, out TrainingPolicyAsset _);
            int repeatEvents = 0;
            controller.onRepeatRequested.AddListener(() => repeatEvents++);
            controller.errorTrackingAvailable = true;

            Assert.That(controller.BeginTraining("S200"), Is.True);
            controller.CompleteAttempt(true);
            Assert.That(controller.LastRecord, Is.Not.Null);
            Assert.That(controller.HasUnsavedRecord, Is.True);
            Assert.That(controller.LastRecord.decision.action, Is.EqualTo(TrainingAction.Repeat));

            controller.ApplyDecision();
            Assert.That(repeatEvents, Is.Zero, "保存失败时不允许执行训练安排。");
            Assert.That(controller.LastError, Is.Not.Null);

            File.Delete(blockedDirectory);
            controller.RetrySave();
            Assert.That(controller.HasUnsavedRecord, Is.False);
            Assert.That(controller.LastError, Is.Null);
            controller.ApplyDecision();
            Assert.That(repeatEvents, Is.EqualTo(1));
        }

        [Test]
        public void DuplicateSaveIsIdempotentAndDoesNotOverwriteDifferentContent()
        {
            string directory = NewTemporaryDirectory();
            LocalTrainingStore store = new LocalTrainingStore(directory);
            TrainingSession session = NewSession(new TrainingPolicy(), "S300");
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord record = session.CompleteAttempt(true, 11, DateTime.UtcNow);

            store.Save(record);
            store.Save(record);
            string[] files = Directory.GetFiles(directory, "*.json");
            Assert.That(files.Length, Is.EqualTo(1));

            record.studentId = "S301";
            Assert.Throws<IOException>(() => store.Save(record));
            Assert.That(store.LoadAll().Count, Is.EqualTo(1));
            Assert.That(store.LoadAll()[0].studentId, Is.EqualTo("S300"));

            AdaptiveTrainingController controller = NewController(directory, out TrainingPolicyAsset _);
            Assert.That(controller.LoadRecords().Count, Is.EqualTo(1));
            controller.RetrySave();
            Assert.That(Directory.GetFiles(directory, "*.json").Length, Is.EqualTo(1));
        }

        [Test]
        public void CsvExportProtectsFormulaCells()
        {
            string directory = NewTemporaryDirectory();
            LocalTrainingStore store = new LocalTrainingStore(directory);
            TrainingSession session = NewSession(new TrainingPolicy(), "=SUM(A1)");
            session.BeginAttempt(true, DateTime.UtcNow);
            AttemptRecord record = session.CompleteAttempt(true, 1, DateTime.UtcNow);
            store.Save(record);
            string csvPath = store.ExportCsv();
            string content = File.ReadAllText(csvPath);
            Assert.That(content, Does.Contain("\"'=SUM(A1)\""));
        }

        [Test]
        public void AbortTrainingRecordsInterruptionAndAllowsNewTraining()
        {
            string directory = NewTemporaryDirectory();
            AdaptiveTrainingController controller = NewController(directory, out TrainingPolicyAsset _);
            controller.errorTrackingAvailable = true;
            Assert.That(controller.BeginTraining("S400"), Is.True);
            controller.AbortTraining("离开 M02 模块");
            Assert.That(controller.HasActiveAttempt, Is.False);
            Assert.That(controller.LastRecord, Is.Not.Null);
            Assert.That(controller.LastRecord.interrupted, Is.True);
            Assert.That(controller.LastRecord.errorCodes, Is.Empty);
            Assert.That(controller.LastRecord.decision.action, Is.EqualTo(TrainingAction.TeacherReview));
            Assert.That(controller.HasUnsavedRecord, Is.False);
            Assert.That(controller.BeginTraining("S401"), Is.True);
        }

        [Test]
        public void StudentIdRulesRequireNonEmptyAndTrim()
        {
            Assert.That(M02StudentIdRules.TryValidate(null, out string id, out string error), Is.False);
            Assert.That(error, Is.EqualTo(M02StudentIdRules.EmptyError));
            Assert.That(M02StudentIdRules.TryValidate("   \t ", out id, out error), Is.False);
            Assert.That(error, Is.EqualTo(M02StudentIdRules.EmptyError));
            Assert.That(M02StudentIdRules.TryValidate(new string('A', M02StudentIdRules.MaxLength + 1),
                out id, out error), Is.False);
            Assert.That(M02StudentIdRules.TryValidate("A\nB", out id, out error), Is.False);
            Assert.That(M02StudentIdRules.TryValidate("  S2026-01  ", out id, out error), Is.True);
            Assert.That(error, Is.Null);
            Assert.That(id, Is.EqualTo("S2026-01"));
            Assert.That(M02StudentIdRules.TryValidate("S1", out id, out error), Is.True);
        }

        private TrainingSession NewSession(TrainingPolicy rules, string student)
        {
            return new TrainingSession(student, M02TrainingContract.TaskId, rules, true);
        }

        private AdaptiveTrainingController NewController(string directory, out TrainingPolicyAsset asset)
        {
            GameObject go = new GameObject("M02TrainingControllerTest");
            createdObjects.Add(go);
            AdaptiveTrainingController controller = go.AddComponent<AdaptiveTrainingController>();
            asset = ScriptableObject.CreateInstance<TrainingPolicyAsset>();
            asset.rules = new TrainingPolicy();
            createdObjects.Add(asset);
            controller.policy = asset;
            controller.taskId = M02TrainingContract.TaskId;
            controller.useDemoStorage = false;
            SetPrivateField(controller, "store", new LocalTrainingStore(directory));
            return controller;
        }

        private string NewTemporaryDirectory()
        {
            string directory = Path.Combine(Path.GetTempPath(), "MRAdaptiveTrainingTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            temporaryDirectories.Add(directory);
            return directory;
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FieldInfo field = null;
            Type type = target.GetType();
            while (type != null && field == null)
            {
                field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                type = type.BaseType;
            }

            Assert.That(field, Is.Not.Null, "Missing field: " + name);
            field.SetValue(target, value);
        }
    }
}
