using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AvatarPoseMaker
{
    public enum PoseEditMode
    {
        PullIK = 0,
        RotateFK = 1,
        IKAndRotate = 2
    }

    public enum BoneEditScope
    {
        Body = 0,
        HandFingers = 1,
        FootToes = 2
    }

    public class PoseBoneInfo
    {
        public Transform Transform;
        public Transform ParentBone;
        public HumanBodyBones HumanBone;
        public bool IsHumanoid;
        public bool IsHandFinger;
        public bool IsFootToe;
        public bool IsExtra;
        public Color Color;
    }

    /// <summary>
    /// Renders skeleton lines, clickable bone handles, IK/FK gizmos, pin indicators,
    /// and a compact SceneView floating HUD.
    /// </summary>
    public static class PoseSceneOverlay
    {
        private static readonly Color ColSelected = new Color(1.0f, 0.72f, 0.15f, 1.0f);
        private static readonly Color ColPinned = new Color(1.0f, 0.25f, 0.75f, 1.0f);
        private static readonly Color ColLine = new Color(0.85f, 0.92f, 1.0f, 0.55f);
        private static readonly Color ColLineExtra = new Color(0.75f, 0.65f, 1.0f, 0.35f);

        public static void DrawSceneGUI(AvatarPoseMakerWindow window, SceneView sceneView)
        {
            if (window == null || !window.IsEditing || window.TargetAnimator == null)
                return;

            if (window.BoneInfos.Count == 0)
            {
                window.EnsureInitializedForTarget();
            }

            Animator animator = window.TargetAnimator;
            Event e = Event.current;

            // Keyboard shortcuts in SceneView (when not navigating with right mouse button)
            HandleShortcuts(window, e);

            // Prevent accidental mesh selection on left-click while in pose edit mode
            if (!e.alt && e.button == 0)
            {
                int controlId = GUIUtility.GetControlID(FocusType.Passive);
                HandleUtility.AddDefaultControl(controlId);
            }

            CompareFunction prevZTest = Handles.zTest;
            Handles.zTest = CompareFunction.Always;

            // 1. Draw skeleton connecting lines (visual only)
            if (window.ShowSkeleton)
            {
                DrawSkeletonLines(window);
            }

            // 2. Draw pin indicators (visual only, Body scope only)
            if (window.EditScope == BoneEditScope.Body)
            {
                DrawPinIndicators(window, animator);
            }

            // 3. Draw active manipulation handle FIRST (only if selected bone belongs to current edit scope)
            if (window.SelectedBone != null && window.IsTransformEditableInCurrentScope(window.SelectedBone))
            {
                DrawSelectedBoneHandle(window, animator, window.SelectedBone);
            }

            // 4. Draw clickable joint buttons (non-selected bones) & highlight sphere (selected bone)
            if (window.ShowSkeleton)
            {
                DrawBoneButtons(window);
            }

            Handles.zTest = prevZTest;

            // 4. Draw compact SceneView HUD
            DrawSceneHUD(window, sceneView);
        }

        private static void HandleShortcuts(AvatarPoseMakerWindow window, Event e)
        {
            if (e.type != EventType.KeyDown || e.control || e.alt || e.shift) return;
            if (EditorGUIUtility.editingTextField) return;
            if (Tools.viewTool == ViewTool.FPS) return;

            switch (e.keyCode)
            {
                case KeyCode.W:
                    window.EditMode = PoseEditMode.PullIK;
                    window.Repaint();
                    e.Use();
                    break;
                case KeyCode.E:
                    window.EditMode = PoseEditMode.RotateFK;
                    window.Repaint();
                    e.Use();
                    break;
                case KeyCode.R:
                    window.EditMode = PoseEditMode.IKAndRotate;
                    window.Repaint();
                    e.Use();
                    break;
                case KeyCode.P:
                    if (window.SelectedBone != null &&
                        PoseIKSolver.TryGetLimbTriplet(window.TargetAnimator, window.SelectedBone, out _, out _, out _, out _, out IKPinTarget pinTarget))
                    {
                        window.TogglePin(pinTarget);
                        window.Repaint();
                        e.Use();
                    }
                    break;
            }
        }

        private static bool IsBoneVisibleAndEditable(AvatarPoseMakerWindow window, PoseBoneInfo info)
        {
            if (info == null || info.Transform == null) return false;

            switch (window.EditScope)
            {
                case BoneEditScope.HandFingers:
                    return info.IsHandFinger;
                case BoneEditScope.FootToes:
                    return info.IsFootToe;
                case BoneEditScope.Body:
                default:
                    if (info.IsHandFinger || info.IsFootToe) return false;
                    if (info.IsExtra && !window.ShowExtraBones) return false;
                    return true;
            }
        }

        private static void DrawSkeletonLines(AvatarPoseMakerWindow window)
        {
            List<PoseBoneInfo> bones = window.BoneInfos;
            bool isDetailScope = (window.EditScope == BoneEditScope.HandFingers || window.EditScope == BoneEditScope.FootToes);
            Color outlineCol = new Color(0f, 0f, 0f, 0.85f);

            for (int i = 0; i < bones.Count; i++)
            {
                PoseBoneInfo info = bones[i];
                if (!IsBoneVisibleAndEditable(window, info)) continue;

                if (info.ParentBone != null)
                {
                    bool isSelectedLink = (info.Transform == window.SelectedBone);
                    Vector3 p0 = info.ParentBone.position;
                    Vector3 p1 = info.Transform.position;

                    if (isDetailScope)
                    {
                        // Dark outline behind finger/toe lines so they pop sharply against skin/clothing/bright backgrounds
                        float width = isSelectedLink ? 4.2f : 3.0f;
                        Handles.color = outlineCol;
                        Handles.DrawAAPolyLine(width + 2.6f, p0, p1);

                        Handles.color = isSelectedLink ? ColSelected : info.Color;
                        Handles.DrawAAPolyLine(width, p0, p1);
                    }
                    else
                    {
                        Handles.color = isSelectedLink ? ColSelected : (info.IsExtra ? ColLineExtra : ColLine);
                        float width = isSelectedLink ? 3.5f : 2.2f;
                        Handles.DrawAAPolyLine(width, p0, p1);
                    }
                }
            }
        }

        private static void DrawBoneButtons(AvatarPoseMakerWindow window)
        {
            List<PoseBoneInfo> bones = window.BoneInfos;
            float baseScale = window.BoneHandleSize;
            bool isDetailScope = (window.EditScope == BoneEditScope.HandFingers || window.EditScope == BoneEditScope.FootToes);
            bool isRepaint = (Event.current.type == EventType.Repaint);
            Camera cam = SceneView.currentDrawingSceneView != null ? SceneView.currentDrawingSceneView.camera : null;
            Vector3 camForward = cam != null ? cam.transform.forward : Vector3.forward;

            for (int i = 0; i < bones.Count; i++)
            {
                PoseBoneInfo info = bones[i];
                if (!IsBoneVisibleAndEditable(window, info)) continue;

                Vector3 pos = info.Transform.position;
                bool isSelected = (info.Transform == window.SelectedBone);
                float handleSize = HandleUtility.GetHandleSize(pos) * baseScale;
                if (info.IsHandFinger || info.IsFootToe) handleSize *= 0.95f;
                else if (info.IsExtra) handleSize *= 0.65f;

                if (isSelected)
                {
                    if (isRepaint)
                    {
                        float selSize = handleSize * 1.45f;
                        if (isDetailScope)
                        {
                            Handles.color = new Color(0f, 0f, 0f, 0.9f);
                            Handles.SphereHandleCap(0, pos, Quaternion.identity, selSize * 1.28f, EventType.Repaint);
                            Handles.color = Color.white;
                            Handles.DrawWireDisc(pos, camForward, selSize * 0.85f);
                        }
                        Handles.color = ColSelected;
                        Handles.SphereHandleCap(0, pos, Quaternion.identity, selSize, EventType.Repaint);
                    }
                    continue;
                }

                // Draw dark halo behind finger/toe joint dots for high contrast
                if (isDetailScope && isRepaint)
                {
                    Handles.color = new Color(0f, 0f, 0f, 0.88f);
                    Handles.SphereHandleCap(0, pos, Quaternion.identity, handleSize * 1.32f, EventType.Repaint);
                }

                Handles.color = info.Color;
                if (Handles.Button(pos, Quaternion.identity, handleSize, handleSize * 1.55f, Handles.SphereHandleCap))
                {
                    window.SelectBone(info.Transform);
                    window.Repaint();
                }
            }
        }

        private static void DrawPinIndicators(AvatarPoseMakerWindow window, Animator animator)
        {
            if (!animator.isHuman) return;

            PinState[] pins = window.Pins;
            for (int i = 0; i < pins.Length && i < 4; i++)
            {
                if (!pins[i].IsPinned) continue;

                Vector3 pos = pins[i].WorldPosition;
                float size = HandleUtility.GetHandleSize(pos) * 0.14f;

                Handles.color = ColPinned;
                Handles.DrawWireCube(pos, Vector3.one * size);
                Handles.DrawSolidDisc(pos, SceneView.currentDrawingSceneView != null ? SceneView.currentDrawingSceneView.camera.transform.forward : Vector3.forward, size * 0.22f);
            }
        }

        private static void DrawSelectedBoneHandle(AvatarPoseMakerWindow window, Animator animator, Transform selected)
        {
            Vector3 currentPos = selected.position;
            Quaternion handleRot = window.UseLocalRotationSpace ? selected.rotation : Quaternion.identity;

            PoseEditMode mode = window.EditMode;
            bool doPull = (mode == PoseEditMode.PullIK || mode == PoseEditMode.IKAndRotate);
            bool doRotate = (mode == PoseEditMode.RotateFK || mode == PoseEditMode.IKAndRotate);

            // Rotation handle (drawn first or alongside position handle)
            if (doRotate)
            {
                EditorGUI.BeginChangeCheck();
                Quaternion newRot = Handles.RotationHandle(selected.rotation, currentPos);
                if (EditorGUI.EndChangeCheck())
                {
                    window.RecordAllBonesUndo("Rotate Bone");
                    selected.rotation = newRot;

                    Transform hips = animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
                    if (window.EnforceHumanJointLimits && window.HumanLimits.IsValid &&
                        selected != hips && selected != animator.transform)
                    {
                        window.HumanLimits.EnforceStrictHumanLimits(window.HumanJointLimitScale, preserveHipsTransform: true);
                    }

                    // If this bone is pinned, update its pin rotation
                    if (PoseIKSolver.TryGetLimbTriplet(animator, selected, out _, out _, out _, out _, out IKPinTarget pinType))
                    {
                        if (window.Pins[(int)pinType].IsPinned)
                        {
                            window.Pins[(int)pinType].WorldRotation = selected.rotation;
                        }
                    }

                    // Keep other pinned limbs fixed
                    PoseIKSolver.ApplyPins(
                        animator,
                        window.Pins,
                        excludedTip: selected,
                        poleOffsets: window.LimbPoleOffsets,
                        humanLimits: window.HumanLimits,
                        enforceHumanLimits: window.EnforceHumanJointLimits,
                        humanLimitScale: window.HumanJointLimitScale);
                    window.TryAutoGround(selected);
                    EditorUtility.SetDirty(animator);
                    window.Repaint();
                }
            }

            // Position (Pull IK) handle
            if (doPull)
            {
                EditorGUI.BeginChangeCheck();
                Vector3 newPos = Handles.PositionHandle(currentPos, handleRot);
                if (EditorGUI.EndChangeCheck())
                {
                    ApplyPull(window, animator, selected, newPos);
                    window.TryAutoGround(selected);
                    EditorUtility.SetDirty(animator);
                    window.Repaint();
                }
            }
        }

        private static void ApplyPull(AvatarPoseMakerWindow window, Animator animator, Transform selected, Vector3 targetPos)
        {
            Transform hips = animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;

            // Case 1: Hips or root bone -> direct translation + preserve pinned limbs
            if (selected == hips || selected == animator.transform || selected.parent == animator.transform)
            {
                window.RecordAllBonesUndo("Move Hips / Root");
                selected.position = targetPos;
                PoseIKSolver.ApplyPins(
                    animator,
                    window.Pins,
                    excludedTip: null,
                    poleOffsets: window.LimbPoleOffsets,
                    humanLimits: window.HumanLimits,
                    enforceHumanLimits: window.EnforceHumanJointLimits,
                    humanLimitScale: window.HumanJointLimitScale);
                return;
            }

            // Case 2: Standard Humanoid Hand or Foot -> Joint-state-aware 2-Bone IK + Shoulder Assist + Human Limits
            if (window.UseTwoBoneIKForLimbs &&
                PoseIKSolver.TryGetLimbTriplet(animator, selected, out _, out _, out Transform tip, out _, out IKPinTarget pinType))
            {
                window.RecordAllBonesUndo("Pull Limb IK");
                float poleOffset = window.LimbPoleOffsets[(int)pinType];

                PoseIKSolver.SolveLimbIK(
                    animator,
                    pinType,
                    targetPos,
                    poleOffset,
                    window.PreserveTipRotationOnPull,
                    window.HumanLimits,
                    window.EnforceHumanJointLimits,
                    window.HumanJointLimitScale);

                // If this limb is pinned, update its pin target to where the user dragged it
                if (window.Pins[(int)pinType].IsPinned)
                {
                    window.Pins[(int)pinType].WorldPosition = tip.position;
                    window.Pins[(int)pinType].WorldRotation = tip.rotation;
                }
                return;
            }

            // Case 3: Any other bone (Head, Spine, Elbows, Knees, Fingers, Toes, Tail, Hair, etc.) -> Constrained CCD IK
            Transform stopAt = hips != null ? hips : animator.transform;
            int chainLen = window.CCDChainLength;

            // In HandFingers / FootToes scope, NEVER move the wrist/foot/arm/leg; stop strictly inside fingers/toes
            if (window.EditScope == BoneEditScope.HandFingers && animator.isHuman)
            {
                Transform lHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
                Transform rHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
                Transform handParent = (lHand != null && selected.IsChildOf(lHand)) ? lHand :
                                       (rHand != null && selected.IsChildOf(rHand)) ? rHand : null;
                List<Transform> fingerChain = BuildChainBefore(selected, 3, handParent);
                if (fingerChain.Count > 0)
                {
                    window.RecordAllBonesUndo("Pull Finger CCD IK");
                    PoseIKSolver.SolveCCDIK(
                        selected,
                        fingerChain,
                        targetPos,
                        iterations: 12,
                        damping: 0.7f,
                        preserveTipWorldRotation: false,
                        humanLimits: window.HumanLimits,
                        enforceHumanLimits: window.EnforceHumanJointLimits,
                        humanLimitScale: window.HumanJointLimitScale);
                }
                return;
            }

            if (window.EditScope == BoneEditScope.FootToes && animator.isHuman)
            {
                Transform lFoot = animator.GetBoneTransform(HumanBodyBones.LeftFoot);
                Transform rFoot = animator.GetBoneTransform(HumanBodyBones.RightFoot);
                Transform footParent = (lFoot != null && selected.IsChildOf(lFoot)) ? lFoot :
                                       (rFoot != null && selected.IsChildOf(rFoot)) ? rFoot : null;
                List<Transform> toeChain = BuildChainBefore(selected, 3, footParent);
                if (toeChain.Count > 0)
                {
                    window.RecordAllBonesUndo("Pull Toe CCD IK");
                    PoseIKSolver.SolveCCDIK(
                        selected,
                        toeChain,
                        targetPos,
                        iterations: 12,
                        damping: 0.7f,
                        preserveTipWorldRotation: false,
                        humanLimits: window.HumanLimits,
                        enforceHumanLimits: window.EnforceHumanJointLimits,
                        humanLimitScale: window.HumanJointLimitScale);
                }
                return;
            }

            List<Transform> chain = PoseIKSolver.BuildChain(selected, chainLen, stopAt);

            if (chain.Count > 0)
            {
                window.RecordAllBonesUndo("Pull Bone CCD IK");
                PoseIKSolver.SolveCCDIK(
                    selected,
                    chain,
                    targetPos,
                    iterations: 16,
                    damping: 0.65f,
                    preserveTipWorldRotation: window.PreserveTipRotationOnPull,
                    humanLimits: window.HumanLimits,
                    enforceHumanLimits: window.EnforceHumanJointLimits,
                    humanLimitScale: window.HumanJointLimitScale);

                // Keep pinned limbs in place when pulling upper body / spine / head
                PoseIKSolver.ApplyPins(
                    animator,
                    window.Pins,
                    excludedTip: selected,
                    poleOffsets: window.LimbPoleOffsets,
                    humanLimits: window.HumanLimits,
                    enforceHumanLimits: window.EnforceHumanJointLimits,
                    humanLimitScale: window.HumanJointLimitScale);
            }
            else
            {
                Undo.RecordObject(selected, "Move Bone");
                selected.position = targetPos;
            }
        }

        private static List<Transform> BuildChainBefore(Transform tip, int maxLen, Transform exclusiveStop)
        {
            var chain = new List<Transform>();
            if (tip == null || maxLen <= 0) return chain;

            Transform cur = tip.parent;
            while (cur != null && cur != exclusiveStop && chain.Count < maxLen)
            {
                chain.Add(cur);
                cur = cur.parent;
            }
            return chain;
        }

        private static void DrawSceneHUD(AvatarPoseMakerWindow window, SceneView sceneView)
        {
            Handles.BeginGUI();

            Rect hudRect = new Rect(12, 12, 280, 186);
            GUILayout.BeginArea(hudRect, EditorStyles.helpBox);

            // Header
            GUILayout.BeginHorizontal();
            GUILayout.Label("Avatar Pose Maker", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(1f, 0.45f, 0.45f);
            if (GUILayout.Button("終了", GUILayout.Width(42)))
            {
                window.SetEditing(false);
            }
            GUI.backgroundColor = prevBg;
            GUILayout.EndHorizontal();

            // Edit scope selector (Body / Hand Fingers / Foot Toes)
            GUILayout.BeginHorizontal();
            DrawScopeButton(window, BoneEditScope.Body, "体ボーン", enabled: true);
            DrawScopeButton(window, BoneEditScope.HandFingers, "手の形", enabled: window.HasHandFingerBones);
            DrawScopeButton(window, BoneEditScope.FootToes, "足の指", enabled: window.HasFootToeBones);
            GUILayout.EndHorizontal();

            // Selected bone name
            string boneLabel = window.SelectedBone != null ? window.SelectedBone.name : "(ボーンをクリックして選択)";
            GUILayout.Label($"選択: {boneLabel}", EditorStyles.miniLabel);

            // Mode selector
            GUILayout.BeginHorizontal();
            DrawModeButton(window, PoseEditMode.PullIK, "[W] ひっぱる(IK)");
            DrawModeButton(window, PoseEditMode.RotateFK, "[E] 回す(FK)");
            DrawModeButton(window, PoseEditMode.IKAndRotate, "[R] 両方");
            GUILayout.EndHorizontal();

            // Quick pin buttons (Humanoid only)
            if (window.TargetAnimator != null && window.TargetAnimator.isHuman)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("固定:", EditorStyles.miniLabel, GUILayout.Width(32));
                DrawPinToggleButton(window, IKPinTarget.LeftHand, "左手");
                DrawPinToggleButton(window, IKPinTarget.RightHand, "右手");
                DrawPinToggleButton(window, IKPinTarget.LeftFoot, "左足");
                DrawPinToggleButton(window, IKPinTarget.RightFoot, "右足");
                GUILayout.EndHorizontal();
            }

            // Quick camera look-at row (Humanoid only)
            if (window.TargetAnimator != null && window.TargetAnimator.isHuman)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("カメラ目線にする", EditorStyles.miniButton))
                {
                    window.ApplyCameraLookAtOnce(sceneView);
                }
                Color prevTrack = GUI.backgroundColor;
                if (window.RealTimeCameraLookAt) GUI.backgroundColor = new Color(0.45f, 0.92f, 1.0f);
                if (GUILayout.Button(window.RealTimeCameraLookAt ? "● 追従中" : "リアルタイム追従", EditorStyles.miniButton, GUILayout.Width(104)))
                {
                    window.SetRealTimeCameraLookAt(!window.RealTimeCameraLookAt);
                }
                GUI.backgroundColor = prevTrack;
                GUILayout.EndHorizontal();
            }

            // Quick actions
            GUILayout.BeginHorizontal();
            Color prevGnd = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.55f, 0.92f, 0.72f);
            if (GUILayout.Button("足接地", EditorStyles.miniButton, GUILayout.Width(52)))
            {
                window.SnapFeetToGround(recordUndo: true);
            }
            GUI.backgroundColor = prevGnd;
            if (GUILayout.Button("ボーン戻す", EditorStyles.miniButton))
            {
                window.ResetSelectedBone();
            }
            if (GUILayout.Button("初期ポーズ", EditorStyles.miniButton))
            {
                window.ResetToInitialPose();
            }
            if (GUILayout.Button("反転", EditorStyles.miniButton, GUILayout.Width(38)))
            {
                window.MirrorCurrentPose();
            }
            GUILayout.EndHorizontal();

            GUILayout.EndArea();
            Handles.EndGUI();
        }

        private static void DrawScopeButton(AvatarPoseMakerWindow window, BoneEditScope scope, string label, bool enabled)
        {
            Color prevBg = GUI.backgroundColor;
            Color prevCol = GUI.color;

            if (!enabled)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.32f);
            }
            else if (window.EditScope == scope)
            {
                GUI.backgroundColor = new Color(1.0f, 0.78f, 0.25f);
            }

            using (new EditorGUI.DisabledScope(!enabled))
            {
                if (GUILayout.Button(label, EditorStyles.miniButton))
                {
                    window.SetEditScope(scope);
                }
            }

            GUI.backgroundColor = prevBg;
            GUI.color = prevCol;
        }

        private static void DrawModeButton(AvatarPoseMakerWindow window, PoseEditMode mode, string label)
        {
            Color prev = GUI.backgroundColor;
            if (window.EditMode == mode)
                GUI.backgroundColor = new Color(0.45f, 0.85f, 1.0f);

            if (GUILayout.Button(label, EditorStyles.miniButton))
            {
                window.EditMode = mode;
                window.Repaint();
            }
            GUI.backgroundColor = prev;
        }

        private static void DrawPinToggleButton(AvatarPoseMakerWindow window, IKPinTarget target, string label)
        {
            bool pinned = window.Pins[(int)target].IsPinned;
            Color prev = GUI.backgroundColor;
            if (pinned)
                GUI.backgroundColor = ColPinned;

            if (GUILayout.Button(label, EditorStyles.miniButton))
            {
                window.TogglePin(target);
                window.Repaint();
            }
            GUI.backgroundColor = prev;
        }
    }
}
