#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 把场景步骤树中每个步骤报告器的 enterTopic 规范到其所在节点/题目/步骤，
/// 供旧场景副本一次性修复与本任务回归测试使用。
/// </summary>
public static class TexCore_StepTreeNormalizer
{
    public static readonly string[] AuditedScenePaths =
    {
        "Assets/A_MRNet/Sence/03SingleplayerScene.unity",
        "Assets/A_MRNet/Sence/0809.unity",
        "Assets/A_MRNet/Sence/0607.unity",
        "Assets/A_MRNet/Sence/09.unity",
    };

    [MenuItem("BPF/TexCore/规范所有场景步骤树 enterTopic")]
    public static void NormalizeAllScenes()
    {
        string[] guids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets/A_MRNet/Sence" });
        var paths = new List<string>();
        foreach (string guid in guids)
        {
            paths.Add(AssetDatabase.GUIDToAssetPath(guid));
        }

        paths.Sort(System.StringComparer.Ordinal);
        int total = 0;
        foreach (string path in paths)
        {
            int changed = NormalizeScene(path, true);
            if (changed > 0)
            {
                Debug.Log("[TexCore_StepTreeNormalizer] " + path + " normalized enterTopic x" + changed);
            }

            total += changed;
        }

        AssetDatabase.SaveAssets();
        Debug.Log("[TexCore_StepTreeNormalizer] all scenes normalized, total=" + total);
    }

    public static int NormalizeScene(string path, bool save)
    {
        Scene scene = SceneManager.GetSceneByPath(path);
        bool openedHere = !scene.IsValid() || !scene.isLoaded;
        if (openedHere)
        {
            scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
        }

        int changed = NormalizeLoadedScene(scene);
        if (changed > 0 && save)
        {
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
        }

        if (openedHere && scene.IsValid() && scene.isLoaded)
        {
            EditorSceneManager.CloseScene(scene, true);
        }

        return changed;
    }

    public static int NormalizeLoadedScene(Scene scene)
    {
        int changed = 0;
        TexCore_StepObj[] trees = Resources.FindObjectsOfTypeAll<TexCore_StepObj>();
        for (int t = 0; t < trees.Length; t++)
        {
            TexCore_StepObj tree = trees[t];
            if (tree == null || tree.gameObject.scene != scene || tree.interacterObjs == null)
            {
                continue;
            }

            for (int i = 0; i < tree.interacterObjs.Count; i++)
            {
                NodeObjs node = tree.interacterObjs[i];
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
                        if (step == null || step.stepObjs == null)
                        {
                            continue;
                        }

                        for (int s = 0; s < step.stepObjs.Count; s++)
                        {
                            GameObject go = step.stepObjs[s];
                            if (go == null)
                            {
                                continue;
                            }

                            TexCore_InteracterBase[] components =
                                go.GetComponents<TexCore_InteracterBase>();
                            for (int c = 0; c < components.Length; c++)
                            {
                                TexCore_InteracterBase item = components[c];
                                if (item == null)
                                {
                                    continue;
                                }

                                if (NormalizeInteracter(item, node.nodePrefab, topic.topicPrefab,
                                        step.stepIndex))
                                {
                                    changed++;
                                }
                            }
                        }
                    }
                }
            }
        }

        return changed;
    }

    private static bool NormalizeInteracter(TexCore_InteracterBase item, GameObject nodePrefab,
        GameObject topicPrefab, int stepIndex)
    {
        EnterTopic enter = item.enterTopic;
        bool changed = false;
        if (enter == null)
        {
            enter = new EnterTopic(nodePrefab, topicPrefab, stepIndex);
            item.enterTopic = enter;
            changed = true;
        }
        else
        {
            if (enter.enterNode != nodePrefab)
            {
                enter.enterNode = nodePrefab;
                changed = true;
            }

            if (enter.enterTopic != topicPrefab)
            {
                enter.enterTopic = topicPrefab;
                changed = true;
            }

            if (enter.enterStep != stepIndex)
            {
                enter.enterStep = stepIndex;
                changed = true;
            }
        }

        if (changed)
        {
            EditorUtility.SetDirty(item);
        }

        return changed;
    }
}
#endif
