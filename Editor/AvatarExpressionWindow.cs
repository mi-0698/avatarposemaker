using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    /// <summary>
    /// Separate dockable EditorWindow tab dedicated to avatar expression (BlendShape) editing.
    /// Automatically syncs with AvatarPoseMakerWindow's target avatar when opened from it.
    /// </summary>
    public class AvatarExpressionWindow : EditorWindow
    {
        [SerializeField] private Animator m_targetAnimator;
        public Animator TargetAnimator => m_targetAnimator;
        private readonly PoseExpressionPanel m_panel = new PoseExpressionPanel();
        private Vector2 m_scrollPos;

        [MenuItem("Tools/Avatar Expression Maker")]
        public static void OpenWindow()
        {
            var window = GetWindow<AvatarExpressionWindow>("Avatar Expression");
            window.minSize = new Vector2(300, 380);
            window.Show();
        }

        public static AvatarExpressionWindow OpenWithTarget(Animator target)
        {
            var window = GetWindow<AvatarExpressionWindow>("Avatar Expression");
            window.minSize = new Vector2(300, 380);
            if (target != null)
            {
                window.SetTargetAnimator(target);
            }
            window.Show();
            window.Focus();
            return window;
        }

        /// <summary>
        /// Syncs the target avatar if an Expression tab is currently open.
        /// </summary>
        public static void SyncTargetIfOpen(Animator target)
        {
            if (HasOpenInstances<AvatarExpressionWindow>())
            {
                var window = GetWindow<AvatarExpressionWindow>(utility: false, title: "Avatar Expression", focus: false);
                if (window != null)
                {
                    window.SetTargetAnimator(target);
                }
            }
        }

        private void OnEnable()
        {
            Undo.undoRedoPerformed += OnUndoRedo;

            if (TargetAnimator == null)
            {
                // First try syncing from an open AvatarPoseMakerWindow
                if (HasOpenInstances<AvatarPoseMakerWindow>())
                {
                    var poseWin = GetWindow<AvatarPoseMakerWindow>(utility: false, title: "Avatar Pose Maker", focus: false);
                    if (poseWin != null && poseWin.TargetAnimator != null)
                    {
                        SetTargetAnimator(poseWin.TargetAnimator);
                    }
                }

                // Fallback to current Hierarchy selection
                if (TargetAnimator == null && Selection.activeGameObject != null)
                {
                    Animator found = Selection.activeGameObject.GetComponentInParent<Animator>();
                    if (found != null)
                    {
                        SetTargetAnimator(found);
                    }
                }
            }
            else
            {
                m_panel.Initialize(TargetAnimator);
            }
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
        }

        private void OnUndoRedo()
        {
            SceneView.RepaintAll();
            Repaint();
        }

        public void SetTargetAnimator(Animator animator)
        {
            if (m_targetAnimator == animator && m_panel.CurrentRenderer != null) return;
            m_targetAnimator = animator;
            m_panel.Initialize(m_targetAnimator);
            Repaint();
        }

        private void OnGUI()
        {
            m_scrollPos = EditorGUILayout.BeginScrollView(m_scrollPos);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("ターゲットアバター (表情編集)", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            Animator nextAnimator = (Animator)EditorGUILayout.ObjectField("Avatar", TargetAnimator, typeof(Animator), true);
            if (EditorGUI.EndChangeCheck())
            {
                SetTargetAnimator(nextAnimator);
            }

            if (GUILayout.Button("選択中のアバターをセット"))
            {
                if (Selection.activeGameObject != null)
                {
                    Animator found = Selection.activeGameObject.GetComponentInParent<Animator>();
                    if (found != null)
                    {
                        SetTargetAnimator(found);
                    }
                    else
                    {
                        EditorUtility.DisplayDialog("Avatar Expression", "選択中のオブジェクトまたは親に Animator が見つかりません。", "OK");
                    }
                }
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(4);

            if (TargetAnimator == null)
            {
                EditorGUILayout.HelpBox(
                    "アバターを選択して「選択中のアバターをセット」を押すか、Avatar Pose Maker から開いてください。",
                    MessageType.Info);
            }
            else
            {
                m_panel.DrawGUI();
            }

            EditorGUILayout.EndScrollView();
        }
    }
}
