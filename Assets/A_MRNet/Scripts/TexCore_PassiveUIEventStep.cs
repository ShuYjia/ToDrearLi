using System;
using System.Collections.Generic;
using System.Linq;
using Bpf.Networking;
using MixedReality.Toolkit.UX;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>
/// Reports an authored sequence of UI actions to TexCore without taking
/// ownership of the UI objects or their parent-page visibility.
/// </summary>
[DisallowMultipleComponent]
public sealed class TexCore_PassiveUIEventStep : TexCore_InteracterBase,
    ITexCoreUserCompletionStatus, IBpfNetworkStepReporter
{
    [SerializeField] private GameObject interactionSource;
    [SerializeField] private List<GameObject> orderedSources = new List<GameObject>();
    [SerializeField] private List<bool> textInputCheckpoints = new List<bool>();

    private readonly List<UnityAction> buttonHandlers = new List<UnityAction>();
    private readonly List<UnityAction<string>> inputHandlers = new List<UnityAction<string>>();
    private bool listenersAttached;
    private int completedCheckpointCount;
    private bool stepActive;
    private bool completed;
    private bool userCompleted;

    public bool WasCompletedByUser => userCompleted;

    public GameObject InteractionSource => interactionSource != null
        ? interactionSource
        : gameObject;

    public int CheckpointCount => orderedSources.Count;

    public int CompletedCheckpointCount => completedCheckpointCount;

    public bool IsStepActive => stepActive;

    public bool IsCompleted => completed;

    private string ReadCheckpointInputValue(int index)
    {
        GameObject source = GetCheckpointSource(index);
        if (source == null) return string.Empty;
        InputField field = source.GetComponent<InputField>();
        return field != null ? field.text ?? string.Empty : string.Empty;
    }

    /// <summary>Host 捕获 32 个检查点完成计数与 3 个输入框实际值。</summary>
    public string BuildCollaborationState()
    {
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["count"] = completedCheckpointCount.ToString(),
            ["total"] = orderedSources.Count.ToString(),
            ["active"] = stepActive ? "True" : "False",
            ["done"] = completed ? "True" : "False",
        };
        for (int i = 0; i < orderedSources.Count; i++)
        {
            if (IsTextInputCheckpoint(i))
            {
                map["v" + i] = ReadCheckpointInputValue(i);
            }
        }

        return BpfCollabJson.Serialize(map);
    }

    /// <summary>Client 应用 Host 权威检查点进度与输入值，不触发本地完成/请求。</summary>
    public void ApplyCollaborationState(string stateJson, int stateVersion)
    {
        if (string.IsNullOrEmpty(stateJson)) return;
        Dictionary<string, string> map = BpfCollabJson.Parse(stateJson);
        if (!map.ContainsKey("count")) return;

        for (int i = 0; i < orderedSources.Count; i++)
        {
            if (!IsTextInputCheckpoint(i)) continue;
            string value = BpfCollabJson.Get(stateJson, "v" + i, string.Empty);
            GameObject source = GetCheckpointSource(i);
            InputField field = source != null ? source.GetComponent<InputField>() : null;
            if (field != null && field.text != value)
            {
                field.SetTextWithoutNotify(value ?? string.Empty);
            }
        }

        int total = orderedSources.Count;
        completedCheckpointCount = Mathf.Clamp(
            BpfCollabJson.GetInt(stateJson, "count", completedCheckpointCount), 0, total);
        stepActive = BpfCollabJson.GetBool(stateJson, "active", stepActive);
        completed = BpfCollabJson.GetBool(stateJson, "done", completed);
    }

    /// <summary>Host 权威执行一个检查点：顺序、输入非空、输入值落回 Host UI。</summary>
    public bool TryHandleCollaborationCheckpoint(int checkpointIndex, string inputValue, out string error)
    {
        error = string.Empty;
        if (!stepActive || completed)
        {
            error = "checkpoint_step_inactive";
            return false;
        }

        if (checkpointIndex != completedCheckpointCount)
        {
            error = "checkpoint_out_of_order";
            return false;
        }

        if (checkpointIndex < 0 || checkpointIndex >= orderedSources.Count)
        {
            error = "checkpoint_index_invalid";
            return false;
        }

        if (IsTextInputCheckpoint(checkpointIndex))
        {
            if (string.IsNullOrWhiteSpace(inputValue))
            {
                error = "checkpoint_input_empty";
                return false;
            }

            InputField field = orderedSources[checkpointIndex] != null
                ? orderedSources[checkpointIndex].GetComponent<InputField>()
                : null;
            if (field == null)
            {
                error = "checkpoint_input_missing";
                return false;
            }

            field.SetTextWithoutNotify(inputValue);
        }

        completedCheckpointCount++;
        if (completedCheckpointCount >= orderedSources.Count)
        {
            completed = true;
            userCompleted = true;
            stepActive = false;
            TexCore_BusinessManager.OnClick(gameObject);
        }

        return true;
    }

    public GameObject GetCheckpointSource(int index)
    {
        return index >= 0 && index < orderedSources.Count
            ? orderedSources[index]
            : null;
    }

    public bool IsTextInputCheckpoint(int index)
    {
        return index >= 0 && index < textInputCheckpoints.Count &&
            textInputCheckpoints[index];
    }

    public void ConfigureSequence(GameObject source, IEnumerable<GameObject> sources,
        IEnumerable<bool> textInputs)
    {
        List<GameObject> configuredSources = sources == null
            ? new List<GameObject>()
            : sources.ToList();
        List<bool> configuredTextInputs = textInputs == null
            ? new List<bool>()
            : textInputs.ToList();

        if (source == null || configuredSources.Count == 0 ||
            configuredSources.Count != configuredTextInputs.Count)
        {
            throw new ArgumentException("09 AGV 配网检查点配置无效。");
        }

        if (configuredSources.Any(value => value == null) ||
            configuredSources.Distinct().Count() != configuredSources.Count)
        {
            throw new ArgumentException("09 AGV 配网检查点必须是唯一的原始 UI 控件。");
        }

        for (int index = 0; index < configuredSources.Count; index++)
        {
            if (configuredTextInputs[index])
            {
                if (configuredSources[index].GetComponent<InputField>() == null)
                {
                    throw new ArgumentException("09 AGV 配网输入检查点缺少 InputField。");
                }
            }
            else if (configuredSources[index].GetComponent<PressableButton>() == null)
            {
                throw new ArgumentException("09 AGV 配网按钮检查点缺少 PressableButton。");
            }
        }

        DetachListeners();
        interactionSource = source;
        orderedSources = configuredSources;
        textInputCheckpoints = configuredTextInputs;
        completedCheckpointCount = 0;
        AttachListeners();
    }

    private void Awake()
    {
        AttachListeners();
    }

    public new void OnEnable()
    {
        base.OnEnable();
        AttachListeners();
    }

    private void OnDisable()
    {
        DetachListeners();
        base.OnDisabel();
    }

    public override void UnFinished()
    {
        completedCheckpointCount = 0;
        completed = false;
        userCompleted = false;
        stepActive = false;
    }

    public override void UnderWay()
    {
        if (!stepActive)
        {
            completedCheckpointCount = 0;
        }

        completed = false;
        userCompleted = false;
        stepActive = true;
    }

    public override void OnTrigger()
    {
        completed = true;
        stepActive = false;
    }

    public override void Finish()
    {
        completed = true;
        stepActive = false;
    }

    private void AttachListeners()
    {
        if (!Application.isPlaying || listenersAttached ||
            orderedSources.Count != textInputCheckpoints.Count)
        {
            return;
        }

        buttonHandlers.Clear();
        inputHandlers.Clear();
        for (int index = 0; index < orderedSources.Count; index++)
        {
            int checkpointIndex = index;
            GameObject source = orderedSources[index];
            if (source == null)
            {
                buttonHandlers.Add(null);
                inputHandlers.Add(null);
                continue;
            }

            if (textInputCheckpoints[index])
            {
                InputField inputField = source.GetComponent<InputField>();
                UnityAction<string> handler = value => HandleInputEndEdit(checkpointIndex, value);
                buttonHandlers.Add(null);
                inputHandlers.Add(handler);
                if (inputField != null)
                {
                    inputField.onEndEdit.AddListener(handler);
                }
            }
            else
            {
                PressableButton button = source.GetComponent<PressableButton>();
                UnityAction handler = () => HandleButtonClick(checkpointIndex);
                buttonHandlers.Add(handler);
                inputHandlers.Add(null);
                if (button != null)
                {
                    button.OnClicked.AddListener(handler);
                }
            }
        }

        listenersAttached = true;
    }

    private void DetachListeners()
    {
        if (!listenersAttached)
        {
            return;
        }

        for (int index = 0; index < orderedSources.Count; index++)
        {
            GameObject source = orderedSources[index];
            if (source == null)
            {
                continue;
            }

            if (index < inputHandlers.Count && inputHandlers[index] != null)
            {
                InputField inputField = source.GetComponent<InputField>();
                if (inputField != null)
                {
                    inputField.onEndEdit.RemoveListener(inputHandlers[index]);
                }
            }

            if (index < buttonHandlers.Count && buttonHandlers[index] != null)
            {
                PressableButton button = source.GetComponent<PressableButton>();
                if (button != null)
                {
                    button.OnClicked.RemoveListener(buttonHandlers[index]);
                }
            }
        }

        buttonHandlers.Clear();
        inputHandlers.Clear();
        listenersAttached = false;
    }

    private void HandleInputEndEdit(int checkpointIndex, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            CompleteCheckpoint(checkpointIndex);
        }
    }

    private void HandleButtonClick(int checkpointIndex)
    {
        CompleteCheckpoint(checkpointIndex);
    }

    private void CompleteCheckpoint(int checkpointIndex)
    {
        if (!stepActive || completed || checkpointIndex != completedCheckpointCount)
        {
            return;
        }

        if (!BpfStepAuthority.IsRemoteApplying && BpfCollaborationRequestApi.IsPlayingClient())
        {
            string value = IsTextInputCheckpoint(checkpointIndex)
                ? ReadCheckpointInputValue(checkpointIndex)
                : string.Empty;
            string data = BpfCollabJson.FromPairs(
                "index", checkpointIndex.ToString(),
                "value", value);
            // 每一步检查点都由 Host 排序/校验，任一成员操作后广播进度。
            if (BpfCollaborationRequestApi.RequestOperation(
                    BpfOperationKind.ModuleAction, "M09|Checkpoint", gameObject, data, data)
                != BpfStepVerdict.Local)
            {
                return;
            }
        }

        bool isLastCheckpoint = checkpointIndex == orderedSources.Count - 1;
        if (isLastCheckpoint &&
            BpfStepAuthority.BeginUserCompletion(gameObject, "ui_sequence") != BpfStepVerdict.Local)
        {
            // 联机 Client：整组检查点已完成，但完成状态由 Host 产生，
            // 本地不推进计数，等镜像追平后再对齐。
            return;
        }

        completedCheckpointCount++;
        if (completedCheckpointCount < orderedSources.Count)
        {
            return;
        }

        completed = true;
        userCompleted = true;
        stepActive = false;
        TexCore_BusinessManager.OnClick(gameObject);
    }

    public void ApplyRemoteCompletion(ulong senderClientId)
    {
        if (completed)
        {
            return;
        }

        completedCheckpointCount = orderedSources.Count;
        completed = true;
        userCompleted = true;
        stepActive = false;
    }

    public void MarkCompletedByNetwork()
    {
        userCompleted = true;
        if (state != FinishState.已完成)
        {
            SetState(FinishState.已完成);
        }
    }
}
