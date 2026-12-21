using System.Collections.Generic;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit;

/// <summary>
/// 清理 Canvas 层级内误挂的空间操作组件（ObjectManipulator/ConstraintManager 等），
/// 防止 UI 背景板被射线/手抓走并从面板整体上拆下来。
/// 幂等、可重复执行。
/// </summary>
public static class TexCore_UiPanelSanitizer
{
    private const string ScenePath = "Assets/A_MRNet/Sence/03SingleplayerScene.unity";
    private static readonly string[] PrefabRoots =
    {
        "Assets/Resources/BusinessPrefabs",
        "Assets/Resources/TopicPrefabs"
    };

    [MenuItem("TexCore/UI Cleanup/Sanitize UI Panels")]
    public static void SanitizeAllMenu()
    {
        string report = SanitizeAll();
        Debug.Log("[UiPanelSanitizer] " + report);
    }

    public static string SanitizeAll()
    {
        int sceneChanges = 0;
        bool openedScene = false;
        Scene scene = SceneManager.GetSceneByPath(ScenePath);
        if (!scene.IsValid() || !scene.isLoaded)
        {
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
            openedScene = true;
        }

        try
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                sceneChanges += SanitizeHierarchy(root.transform);
                sceneChanges += ClearKnowledgeSampleTexts(root);
            }

            if (sceneChanges > 0)
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene);
            }
        }
        finally
        {
            if (openedScene && scene.IsValid() && scene.isLoaded)
            {
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        int prefabsChanged = 0;
        int prefabChanges = 0;
        HashSet<string> visitedGuids = new HashSet<string>();
        foreach (string rootDir in PrefabRoots)
        {
            if (!AssetDatabase.IsValidFolder(rootDir))
            {
                continue;
            }

            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { rootDir });
            foreach (string guid in guids)
            {
                if (!visitedGuids.Add(guid))
                {
                    continue;
                }

                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject root = PrefabUtility.LoadPrefabContents(path);
                if (root == null)
                {
                    continue;
                }

                try
                {
                    int changes = SanitizeHierarchy(root.transform);
                    if (changes > 0)
                    {
                        PrefabUtility.SaveAsPrefabAsset(root, path);
                        prefabsChanged++;
                        prefabChanges += changes;
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        return "sceneChanges=" + sceneChanges + " prefabsChanged=" + prefabsChanged +
               " prefabChanges=" + prefabChanges;
    }

    private static int ClearKnowledgeSampleTexts(GameObject root)
    {
        int changes = 0;
        foreach (KnowledgeManager knowledge in root.GetComponentsInChildren<KnowledgeManager>(true))
        {
            if (knowledge == null) continue;
            if (ClearTmpText(knowledge.headText)) changes++;
            if (knowledge.trxtRoot != null && ClearTmpText(knowledge.trxtRoot.GetComponent<TMP_Text>()))
            {
                changes++;
            }
        }

        return changes;
    }

    private static bool ClearTmpText(TMP_Text text)
    {
        if (text == null || string.IsNullOrEmpty(text.text))
        {
            return false;
        }

        SerializedObject serialized = new SerializedObject(text);
        SerializedProperty textProperty = serialized.FindProperty("m_text");
        if (textProperty != null)
        {
            textProperty.stringValue = string.Empty;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        text.text = string.Empty;
        EditorUtility.SetDirty(text);
        return true;
    }

    /// <summary>清理指定层级中所有位于 Canvas 层级内的空间操作组件，返回修改计数。</summary>
    public static int SanitizeHierarchy(Transform root)
    {
        if (root == null)
        {
            return 0;
        }

        int changes = 0;
        int uiLayer = LayerMask.NameToLayer("UI");
        Transform[] all = root.GetComponentsInChildren<Transform>(true);
        foreach (Transform t in all)
        {
            if (t == null || t.GetComponentInParent<Canvas>(true) == null)
            {
                continue;
            }

            GameObject go = t.gameObject;
            bool touched = false;

            foreach (ObjectManipulator comp in go.GetComponents<ObjectManipulator>())
            {
                if (comp == null) continue;
                Object.DestroyImmediate(comp);
                touched = true;
                changes++;
            }

            foreach (BoundsControl comp in go.GetComponents<BoundsControl>())
            {
                if (comp == null) continue;
                Object.DestroyImmediate(comp);
                touched = true;
                changes++;
            }

            foreach (ConstraintManager comp in go.GetComponents<ConstraintManager>())
            {
                if (comp == null) continue;
                Object.DestroyImmediate(comp);
                touched = true;
                changes++;
            }

            foreach (MinMaxScaleConstraint comp in go.GetComponents<MinMaxScaleConstraint>())
            {
                if (comp == null) continue;
                Object.DestroyImmediate(comp);
                touched = true;
                changes++;
            }

            if (!touched)
            {
                continue;
            }

            bool keepsCollider = go.GetComponent<PressableButton>() != null
                || go.GetComponent<XRBaseInteractable>() != null
                || go.GetComponent<Selectable>() != null;
            if (!keepsCollider)
            {
                foreach (Collider col in go.GetComponents<Collider>())
                {
                    if (col == null) continue;
                    Object.DestroyImmediate(col);
                    changes++;
                }
            }

            if (uiLayer >= 0 && go.layer != uiLayer)
            {
                go.layer = uiLayer;
                changes++;
            }

            EditorUtility.SetDirty(go);
        }

        return changes;
    }
}
