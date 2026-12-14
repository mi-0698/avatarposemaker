using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    [Serializable]
    public class BlendShapeEntryData
    {
        public string Name;
        public float Weight;
    }

    [Serializable]
    public class ExpressionSnapshot
    {
        public string RendererPath;
        public List<BlendShapeEntryData> Weights = new List<BlendShapeEntryData>();
    }

    public enum ExpressionCategory
    {
        All = 0,
        Eye = 1,
        Mouth = 2,
        Brow = 3,
        ModifiedOnly = 4
    }

    /// <summary>
    /// Separate Expression (BlendShape) editor panel rendered inside the Expression tab of AvatarPoseMakerWindow.
    /// Supports automatic face mesh detection, search & category filters, quick presets,
    /// initial-state restore, Undo/Redo, and JSON / AnimationClip export.
    /// </summary>
    public class PoseExpressionPanel
    {
        private Animator m_animator;
        private readonly List<SkinnedMeshRenderer> m_blendShapeRenderers = new List<SkinnedMeshRenderer>();
        private string[] m_rendererNames = Array.Empty<string>();
        private int m_selectedRendererIndex = -1;

        // Initial weights captured per renderer when avatar is set
        private readonly Dictionary<SkinnedMeshRenderer, float[]> m_initialWeights = new Dictionary<SkinnedMeshRenderer, float[]>();

        // UI state
        private string m_searchQuery = "";
        private ExpressionCategory m_category = ExpressionCategory.All;
        private Vector2 m_listScroll;

        private static readonly string[] CategoryLabels = { "すべて", "目", "口", "眉", "変更中" };

        public SkinnedMeshRenderer CurrentRenderer =>
            (m_selectedRendererIndex >= 0 && m_selectedRendererIndex < m_blendShapeRenderers.Count)
                ? m_blendShapeRenderers[m_selectedRendererIndex]
                : null;

        public void Initialize(Animator animator)
        {
            m_animator = animator;
            m_blendShapeRenderers.Clear();
            m_initialWeights.Clear();
            m_rendererNames = Array.Empty<string>();
            m_selectedRendererIndex = -1;

            if (m_animator == null) return;

            var allSmrs = m_animator.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            int bestIndex = -1;
            int bestScore = -1;

            for (int i = 0; i < allSmrs.Length; i++)
            {
                SkinnedMeshRenderer smr = allSmrs[i];
                if (smr == null || smr.sharedMesh == null || smr.sharedMesh.blendShapeCount <= 0)
                    continue;

                int idx = m_blendShapeRenderers.Count;
                m_blendShapeRenderers.Add(smr);

                // Capture initial blendshape weights
                int count = smr.sharedMesh.blendShapeCount;
                float[] weights = new float[count];
                for (int b = 0; b < count; b++)
                {
                    weights[b] = smr.GetBlendShapeWeight(b);
                }
                m_initialWeights[smr] = weights;

                // Score to auto-pick the main face mesh ("Body" or "Face" with most blendshapes)
                int score = count;
                string lower = smr.name.ToLowerInvariant();
                if (lower.Contains("face")) score += 500;
                else if (lower == "body" || lower.Contains("head")) score += 250;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = idx;
                }
            }

            m_rendererNames = new string[m_blendShapeRenderers.Count];
            for (int i = 0; i < m_blendShapeRenderers.Count; i++)
            {
                var smr = m_blendShapeRenderers[i];
                m_rendererNames[i] = $"{smr.name} ({smr.sharedMesh.blendShapeCount})";
            }

            m_selectedRendererIndex = bestIndex;
        }

        public void DrawGUI()
        {
            if (m_animator == null) return;

            if (m_blendShapeRenderers.Count == 0)
            {
                EditorGUILayout.HelpBox("このアバターには BlendShape（シェイプキー）を持つ SkinnedMeshRenderer が見つかりません。", MessageType.Warning);
                return;
            }

            // 1. Target Mesh Selector
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("表情メッシュ (BlendShape)", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            m_selectedRendererIndex = EditorGUILayout.Popup("対象メッシュ", m_selectedRendererIndex, m_rendererNames);
            if (GUILayout.Button("再検出", GUILayout.Width(56)))
            {
                Initialize(m_animator);
            }
            EditorGUILayout.EndHorizontal();

            SkinnedMeshRenderer smr = CurrentRenderer;
            if (smr == null || smr.sharedMesh == null)
            {
                EditorGUILayout.EndVertical();
                return;
            }

            // 2. Reset & Initial Actions
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("すべて 0 にする"))
            {
                ResetAllToZero(smr);
            }
            if (GUILayout.Button("初期表情に戻す"))
            {
                RestoreInitialWeights(smr);
            }
            if (GUILayout.Button("現在を初期登録", GUILayout.Width(100)))
            {
                CaptureInitialWeights(smr);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(4);

            // 3. Quick Expression Presets (auto-matched by name)
            DrawQuickPresets(smr);

            EditorGUILayout.Space(4);

            // 4. Filter & Search
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("検索", GUILayout.Width(32));
            m_searchQuery = EditorGUILayout.TextField(m_searchQuery);
            if (!string.IsNullOrEmpty(m_searchQuery) && GUILayout.Button("×", GUILayout.Width(22)))
            {
                m_searchQuery = "";
                GUI.FocusControl(null);
            }
            EditorGUILayout.EndHorizontal();

            m_category = (ExpressionCategory)GUILayout.Toolbar((int)m_category, CategoryLabels);
            EditorGUILayout.Space(3);

            // 5. BlendShape Sliders List
            DrawBlendShapeList(smr);
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(4);

            // 6. Save / Load Expression
            DrawExpressionIO(smr);
        }

        private void DrawQuickPresets(SkinnedMeshRenderer smr)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("クイック表情 (シェイプキー名から自動適用)", EditorStyles.miniBoldLabel);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("笑顔", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "smile", "joy", "happy", "笑顔", "笑い", "にっこり" });
            if (GUILayout.Button("ウィンク", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "wink", "ウィンク", "ウインク" });
            if (GUILayout.Button("まばたき", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "blink", "まばたき", "目閉じ", "close" });
            if (GUILayout.Button("驚き", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "surprise", "shock", "驚き", "びっくり" });
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("怒り", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "angry", "anger", "怒り", "怒る" });
            if (GUILayout.Button("悲しみ", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "sad", "sorrow", "cry", "悲しみ", "困る", "泣き" });
            if (GUILayout.Button("口「あ」", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "vrc.v_aa", "mouth_a", "あ", "aa" });
            if (GUILayout.Button("ジト目", EditorStyles.miniButton))
                ApplyQuickPreset(smr, new[] { "jito", "jitome", "ジト目", "じと目" });
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawBlendShapeList(SkinnedMeshRenderer smr)
        {
            Mesh mesh = smr.sharedMesh;
            int count = mesh.blendShapeCount;
            string queryLower = string.IsNullOrWhiteSpace(m_searchQuery) ? null : m_searchQuery.Trim().ToLowerInvariant();

            m_listScroll = EditorGUILayout.BeginScrollView(m_listScroll, GUILayout.MinHeight(220), GUILayout.MaxHeight(420));

            int shownCount = 0;
            for (int i = 0; i < count; i++)
            {
                string shapeName = mesh.GetBlendShapeName(i);
                float weight = smr.GetBlendShapeWeight(i);

                if (!MatchesFilter(shapeName, weight, queryLower, m_category))
                    continue;

                shownCount++;

                bool isModified = weight > 0.01f;
                Color prevColor = GUI.color;
                if (isModified) GUI.color = new Color(0.82f, 1.0f, 0.85f);

                EditorGUILayout.BeginHorizontal();
                EditorGUI.BeginChangeCheck();
                float newWeight = EditorGUILayout.Slider(new GUIContent(shapeName, shapeName), weight, 0f, 100f);
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(smr, "Change BlendShape");
                    smr.SetBlendShapeWeight(i, newWeight);
                    EditorUtility.SetDirty(smr);
                    SceneView.RepaintAll();
                }

                using (new EditorGUI.DisabledScope(!isModified))
                {
                    if (GUILayout.Button("0", EditorStyles.miniButton, GUILayout.Width(22)))
                    {
                        Undo.RecordObject(smr, "Reset BlendShape");
                        smr.SetBlendShapeWeight(i, 0f);
                        EditorUtility.SetDirty(smr);
                        SceneView.RepaintAll();
                    }
                }
                EditorGUILayout.EndHorizontal();

                GUI.color = prevColor;
            }

            if (shownCount == 0)
            {
                EditorGUILayout.LabelField("該当するシェイプキーがありません。", EditorStyles.centeredGreyMiniLabel);
            }

            EditorGUILayout.EndScrollView();
        }

        private void DrawExpressionIO(SkinnedMeshRenderer smr)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("表情の保存・読み込み", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("表情 JSON 保存"))
            {
                ExportExpressionJson(smr);
            }
            if (GUILayout.Button("表情 JSON 読込"))
            {
                ImportExpressionJson(smr);
            }
            EditorGUILayout.EndHorizontal();

            if (GUILayout.Button("表情を AnimationClip (.anim) として書き出し"))
            {
                ExportExpressionClip(smr);
            }

            EditorGUILayout.EndVertical();
        }

        private static bool MatchesFilter(string name, float weight, string queryLower, ExpressionCategory category)
        {
            if (category == ExpressionCategory.ModifiedOnly && weight <= 0.01f)
                return false;

            string lower = name.ToLowerInvariant();
            if (queryLower != null && !lower.Contains(queryLower))
                return false;

            switch (category)
            {
                case ExpressionCategory.Eye:
                    return lower.Contains("eye") || lower.Contains("blink") || lower.Contains("wink") ||
                           lower.Contains("pupil") || lower.Contains("iris") || lower.Contains("look") ||
                           name.Contains("目") || name.Contains("瞳") || name.Contains("まばたき") || name.Contains("ウィンク");

                case ExpressionCategory.Mouth:
                    return lower.Contains("mouth") || lower.Contains("lip") || lower.Contains("vrc.v_") ||
                           lower.Contains("tongue") || lower.Contains("smile") || lower.Contains("grin") ||
                           lower.Contains("teeth") || lower.Contains("jaw") ||
                           name.Contains("口") || name.Contains("舌") || name.Contains("歯") ||
                           name == "あ" || name == "い" || name == "う" || name == "え" || name == "お";

                case ExpressionCategory.Brow:
                    return lower.Contains("brow") || lower.Contains("eyebrow") || name.Contains("眉");

                default:
                    return true;
            }
        }

        private void ApplyQuickPreset(SkinnedMeshRenderer smr, string[] keywords)
        {
            Mesh mesh = smr.sharedMesh;
            int count = mesh.blendShapeCount;
            int bestIdx = -1;
            int bestScore = int.MaxValue;

            for (int i = 0; i < count; i++)
            {
                string name = mesh.GetBlendShapeName(i);
                string lower = name.ToLowerInvariant();

                for (int k = 0; k < keywords.Length; k++)
                {
                    string kw = keywords[k].ToLowerInvariant();
                    if (lower == kw)
                    {
                        bestIdx = i;
                        bestScore = -1;
                        break;
                    }
                    if (lower.Contains(kw))
                    {
                        // Prefer shorter exact-like names (e.g., "Smile" over "Smile_Left_Small")
                        int score = name.Length + k * 10;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestIdx = i;
                        }
                    }
                }
                if (bestScore == -1) break;
            }

            if (bestIdx >= 0)
            {
                Undo.RecordObject(smr, "Apply Expression Preset");
                // Toggle between 100 and 0 if already active
                float current = smr.GetBlendShapeWeight(bestIdx);
                smr.SetBlendShapeWeight(bestIdx, current > 50f ? 0f : 100f);
                EditorUtility.SetDirty(smr);
                SceneView.RepaintAll();
            }
            else
            {
                EditorUtility.DisplayDialog("Avatar Pose Maker", "該当する名前のシェイプキーが見つかりませんでした。検索欄から手動で調整してください。", "OK");
            }
        }

        private void ResetAllToZero(SkinnedMeshRenderer smr)
        {
            Undo.RecordObject(smr, "Reset Expression to Zero");
            int count = smr.sharedMesh.blendShapeCount;
            for (int i = 0; i < count; i++)
            {
                smr.SetBlendShapeWeight(i, 0f);
            }
            EditorUtility.SetDirty(smr);
            SceneView.RepaintAll();
        }

        private void CaptureInitialWeights(SkinnedMeshRenderer smr)
        {
            int count = smr.sharedMesh.blendShapeCount;
            float[] weights = new float[count];
            for (int i = 0; i < count; i++)
            {
                weights[i] = smr.GetBlendShapeWeight(i);
            }
            m_initialWeights[smr] = weights;
        }

        private void RestoreInitialWeights(SkinnedMeshRenderer smr)
        {
            if (!m_initialWeights.TryGetValue(smr, out float[] weights)) return;
            Undo.RecordObject(smr, "Restore Initial Expression");
            int count = Mathf.Min(weights.Length, smr.sharedMesh.blendShapeCount);
            for (int i = 0; i < count; i++)
            {
                smr.SetBlendShapeWeight(i, weights[i]);
            }
            EditorUtility.SetDirty(smr);
            SceneView.RepaintAll();
        }

        private void ExportExpressionJson(SkinnedMeshRenderer smr)
        {
            string defaultName = m_animator.gameObject.name + "_Expression";
            string path = EditorUtility.SaveFilePanel("Save Expression JSON", Application.dataPath, defaultName, "json");
            if (string.IsNullOrEmpty(path)) return;

            var snapshot = new ExpressionSnapshot
            {
                RendererPath = PoseDataUtility.GetRelativePath(m_animator.transform, smr.transform)
            };

            Mesh mesh = smr.sharedMesh;
            for (int i = 0; i < mesh.blendShapeCount; i++)
            {
                float w = smr.GetBlendShapeWeight(i);
                if (w > 0.001f)
                {
                    snapshot.Weights.Add(new BlendShapeEntryData
                    {
                        Name = mesh.GetBlendShapeName(i),
                        Weight = w
                    });
                }
            }

            File.WriteAllText(path, JsonUtility.ToJson(snapshot, true));
            AssetDatabase.Refresh();
        }

        private void ImportExpressionJson(SkinnedMeshRenderer smr)
        {
            string path = EditorUtility.OpenFilePanel("Load Expression JSON", Application.dataPath, "json");
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            ExpressionSnapshot snapshot = JsonUtility.FromJson<ExpressionSnapshot>(File.ReadAllText(path));
            if (snapshot == null || snapshot.Weights == null) return;

            Undo.RecordObject(smr, "Load Expression JSON");
            Mesh mesh = smr.sharedMesh;
            for (int i = 0; i < mesh.blendShapeCount; i++)
            {
                smr.SetBlendShapeWeight(i, 0f);
            }

            foreach (var entry in snapshot.Weights)
            {
                int idx = mesh.GetBlendShapeIndex(entry.Name);
                if (idx >= 0)
                {
                    smr.SetBlendShapeWeight(idx, entry.Weight);
                }
            }

            EditorUtility.SetDirty(smr);
            SceneView.RepaintAll();
        }

        private void ExportExpressionClip(SkinnedMeshRenderer smr)
        {
            string defaultName = m_animator.gameObject.name + "_Expression.anim";
            string assetPath = EditorUtility.SaveFilePanelInProject("Export Expression as AnimationClip", defaultName, "anim", "Choose a location in Assets to save the expression AnimationClip.");
            if (string.IsNullOrEmpty(assetPath)) return;

            var clip = new AnimationClip { frameRate = 60f };
            string relPath = PoseDataUtility.GetRelativePath(m_animator.transform, smr.transform);
            Mesh mesh = smr.sharedMesh;

            for (int i = 0; i < mesh.blendShapeCount; i++)
            {
                float w = smr.GetBlendShapeWeight(i);
                if (w > 0.001f)
                {
                    string propName = "blendShape." + mesh.GetBlendShapeName(i);
                    var binding = EditorCurveBinding.FloatCurve(relPath, typeof(SkinnedMeshRenderer), propName);
                    AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(new Keyframe(0f, w)));
                }
            }

            AnimationClip existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetPath);
            if (existing != null)
            {
                EditorUtility.CopySerialized(clip, existing);
                AssetDatabase.SaveAssets();
            }
            else
            {
                AssetDatabase.CreateAsset(clip, assetPath);
                AssetDatabase.SaveAssets();
            }

            EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<AnimationClip>(assetPath));
        }
    }
}
