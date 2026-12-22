using System;
using Bpf.Networking;
using MixedReality.Toolkit.UX;
using UnityEngine;

/// <summary>
/// M02 “完成整个模块”步骤的完成报告器。
///
/// 单机自适应训练启用时，学生点击 END 关闭按钮只记录最后一步完成并通知
/// M02 训练适配层，不立即推进原流程；只有训练结果保存成功且判定允许继续后，
/// 适配层才调用 <see cref="ContinueOriginalFlow"/> 走回原有 Panel_Operate 流程。
/// 未启用训练（或多人会话首期不接入训练）时保持原 TexCore_ClickObjectStep 行为。
/// </summary>
[DisallowMultipleComponent]
public sealed class TexCore_M02TrainingCompletionStep : TexCore_InteracterBase, ITexCoreUserCompletionStatus,
    IBpfNetworkStepReporter
{
    private PressableButton pressableButton;
    private TexCore_ClickObjectStep guidance;
    private bool stepActive;
    private bool completed;
    private bool userCompleted;
    private bool forwarded;
    private bool holdForTraining;

    public bool WasCompletedByUser => userCompleted;

    public bool IsHoldingForTraining => holdForTraining;

    public bool CanContinueOriginalFlow => completed && userCompleted && !forwarded;

    public bool OriginalFlowForwarded => forwarded;

    public event Action CompletedByUser;

    public void Configure(PressableButton button, TexCore_ClickObjectStep guidanceStep = null)
    {
        pressableButton = button != null ? button : GetComponent<PressableButton>();
        guidance = guidanceStep;
        SyncListener();
        ApplyInteractionState();
        HideGuidance();
    }

    public void SetHoldForTraining(bool hold)
    {
        holdForTraining = hold;
    }

    private void Awake()
    {
        if (pressableButton == null) pressableButton = GetComponent<PressableButton>();
    }

    public new void OnEnable()
    {
        base.OnEnable();
        if (pressableButton == null) pressableButton = GetComponent<PressableButton>();
        SyncListener();
        ApplyInteractionState();
        HideGuidance();
    }

    private void OnDisable()
    {
        if (pressableButton != null) pressableButton.OnClicked.RemoveListener(HandleClicked);
        HideGuidance();
        base.OnDisabel();
    }

    public override void UnFinished()
    {
        completed = false;
        userCompleted = false;
        stepActive = false;
        forwarded = false;
        ApplyInteractionState();
        HideGuidance();
        TexCore_08BackpackController.NotifyStepEnded(gameObject);
    }

    public override void UnderWay()
    {
        completed = false;
        stepActive = true;
        ApplyInteractionState();
        ShowGuidance();
        TexCore_08BackpackController.NotifyStepStarted(gameObject, gameObject);
    }

    public override void OnTrigger()
    {
        completed = true;
        stepActive = false;
        ApplyInteractionState();
        HideGuidance();
        TexCore_08BackpackController.NotifyStepEnded(gameObject);
    }

    public override void Finish()
    {
        completed = true;
        stepActive = false;
        ApplyInteractionState();
        HideGuidance();
        TexCore_08BackpackController.NotifyStepEnded(gameObject);
    }

    private void HandleClicked()
    {
        if (!stepActive || completed) return;

        if (holdForTraining)
        {
            // 单机训练：先标记本步骤完成并交给适配层提交尝试，
            // 不在此处调用 TexCore_BusinessManager，避免绕过训练结果直接进入下一模块。
            completed = true;
            userCompleted = true;
            stepActive = false;
            ApplyInteractionState();
            HideGuidance();
            TexCore_08BackpackController.NotifyStepEnded(gameObject);
            CompletedByUser?.Invoke();
            return;
        }

        if (BpfStepAuthority.BeginUserCompletion(gameObject, "click_object") != BpfStepVerdict.Local)
        {
            return;
        }

        completed = true;
        userCompleted = true;
        stepActive = false;
        ApplyInteractionState();
        HideGuidance();
        TexCore_08BackpackController.NotifyStepEnded(gameObject);
        TexCore_BusinessManager.OnClick(gameObject);
    }

    /// <summary>
    /// 训练判定允许继续后，才把已经完成的最后一步交回原 M02/Panel_Operate 流程。
    /// </summary>
    public bool ContinueOriginalFlow()
    {
        if (!completed || !userCompleted || forwarded) return false;
        forwarded = true;
        TexCore_BusinessManager.OnClick(gameObject);
        return true;
    }

    /// <summary>
    /// 整项 M02 重练前清空完成步骤的完成标记、按钮状态与引导高亮。
    /// </summary>
    public void ResetForTrainingAttempt()
    {
        SetState(FinishState.未完成);
        forwarded = false;
    }

    public void ApplyRemoteCompletion(ulong senderClientId)
    {
        if (completed) return;
        completed = true;
        userCompleted = true;
        stepActive = false;
        ApplyInteractionState();
        HideGuidance();
        TexCore_08BackpackController.NotifyStepEnded(gameObject);
    }

    public void MarkCompletedByNetwork()
    {
        userCompleted = true;
        if (state != FinishState.已完成) SetState(FinishState.已完成);
    }

    private void SyncListener()
    {
        if (pressableButton == null) return;
        pressableButton.OnClicked.RemoveListener(HandleClicked);
        pressableButton.OnClicked.AddListener(HandleClicked);
    }

    private void ApplyInteractionState()
    {
        if (pressableButton != null) pressableButton.enabled = stepActive && !completed;
    }

    private void ShowGuidance()
    {
        if (guidance == null) return;
        if (guidance.gameObject.activeSelf == false) guidance.gameObject.SetActive(true);
        if (guidance.state != FinishState.等待触发) guidance.SetState(FinishState.等待触发);
    }

    private void HideGuidance()
    {
        if (guidance == null) return;
        if (guidance.state != FinishState.未完成) guidance.SetState(FinishState.未完成);
    }
}
