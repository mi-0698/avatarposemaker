using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    public class AvatarPoseMakerWindow : EditorWindow
    {
        // Target & state (serialized so domain reload / tab switching preserves editing state)
        [SerializeField] private Animator m_targetAnimator;
        [SerializeField] private bool m_isEditing;
        [SerializeField] private Transform m_selectedBone;
        [SerializeField] private BoneEditScope m_editScope = BoneEditScope.Body;

        public Animator TargetAnimator => m_targetAnimator;
        public bool IsEditing => m_isEditing;
        public Transform SelectedBone => m_selectedBone;
        public BoneEditScope EditScope => m_editScope;
        public PoseEditMode EditMode = PoseEditMode.PullIK;

        // Bone capability flags
        public bool HasHandFingerBones { get; private set; }
        public bool HasFootToeBones { get; private set; }
        private HandSideSelection m_handSideSelection = HandSideSelection.Both;

        // Settings
        public bool ShowSkeleton = true;
        public bool ShowExtraBones = false;
        public float BoneHandleSize = 0.055f;
        public bool UseTwoBoneIKForLimbs = true;
        public bool PreserveTipRotationOnPull = true;
        public bool UseLocalRotationSpace = false;
        public bool EnforceHumanJointLimits = true;
        public float HumanJointLimitScale = 1.0f;
        public int CCDChainLength = 3;

        // Pinning & Pole offsets (LeftHand, RightHand, LeftFoot, RightFoot)
        public PinState[] Pins = new PinState[4];
        public float[] LimbPoleOffsets = new float[4];

        // Human joint limits
        public PoseHumanLimits HumanLimits { get; } = new PoseHumanLimits();

        // Foot grounding
        public GameObject GroundObject;
        public GroundFootMode GroundFootMode = GroundFootMode.LowestFoot;
        public GroundMoveTarget GroundMoveTarget = GroundMoveTarget.AvatarRoot;
        public float FootSoleOffset = 0.0f;
        public bool AutoGroundOnPoseChange = false;

        // Camera LookAt (face only)
        public LookAtCameraSource LookAtSource = LookAtCameraSource.SceneViewCamera;
        public Camera CustomLookAtCamera;
        public LookAtSettings LookAtConfig = LookAtSettings.Default;
        public bool RealTimeCameraLookAt { get; private set; }
        private readonly PoseLookAtSolver m_lookAtSolver = new PoseLookAtSolver();
        private Vector3 m_lastLookAtTargetPos;
        private bool m_lookAtDirty;

        // Bone cache
        public List<PoseBoneInfo> BoneInfos { get; } = new List<PoseBoneInfo>();
        private readonly List<Transform> m_allBoneTransforms = new List<Transform>();
        private PoseSnapshot m_initialPose;

        // UI state
        private Vector2 m_scrollPos;
        private AnimationClip m_clipToImport;
        private bool m_foldLookAt = false;
        private bool m_foldGround = false;
        private bool m_foldIK = true;
        private bool m_foldBone = true;
        private bool m_foldPoseActions = false;
        private bool m_foldDisplay = false;
        private bool m_foldIO = false;

        [MenuItem("Tools/Avatar Pose Maker")]
        public static void OpenWindow()
        {
            var window = GetWindow<AvatarPoseMakerWindow>("Avatar Pose Maker");
            window.minSize = new Vector2(310, 420);
            window.Show();
        }

        private void OnEnable()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            Undo.undoRedoPerformed += OnUndoRedo;

            // Auto-detect currently selected avatar if none is set
            if (m_targetAnimator == null && Selection.activeGameObject != null)
            {
                Animator found = Selection.activeGameObject.GetComponentInParent<Animator>();
                if (found != null)
                {
                    SetTargetAnimator(found);
                }
            }
            else if (m_targetAnimator != null)
            {
                EnsureInitializedForTarget();
                Tools.hidden = m_isEditing;
                SceneView.RepaintAll();
            }
        }

        public void EnsureInitializedForTarget()
        {
            if (m_targetAnimator == null) return;

            if (BoneInfos.Count == 0 || m_allBoneTransforms.Count == 0)
            {
                BuildBoneList();
            }
            if (m_initialPose == null && m_allBoneTransforms.Count > 0)
            {
                m_initialPose = PoseDataUtility.CaptureSnapshot(m_targetAnimator, m_allBoneTransforms);
            }
            if (!HumanLimits.IsValid)
            {
                HumanLimits.Initialize(m_targetAnimator);
            }
            if (!m_lookAtSolver.IsInitialized)
            {
                m_lookAtSolver.Initialize(m_targetAnimator);
            }
            if (m_selectedBone == null)
            {
                if (m_targetAnimator.isHuman)
                {
                    m_selectedBone = m_targetAnimator.GetBoneTransform(HumanBodyBones.RightHand)
                                     ?? m_targetAnimator.GetBoneTransform(HumanBodyBones.Hips);
                }
                else if (m_allBoneTransforms.Count > 0)
                {
                    m_selectedBone = m_allBoneTransforms[0];
                }
            }
        }

        private void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            Undo.undoRedoPerformed -= OnUndoRedo;
            RealTimeCameraLookAt = false;
            m_lookAtSolver.ClearTrackingBase();
            HumanLimits.Dispose();
            Tools.hidden = false;
        }

        private void OnUndoRedo()
        {
            if (RealTimeCameraLookAt)
            {
                RealTimeCameraLookAt = false;
                m_lookAtSolver.ClearTrackingBase();
            }
            SceneView.RepaintAll();
            Repaint();
        }

        private void OnSceneGUI(SceneView sceneView)
        {
            if (RealTimeCameraLookAt && TargetAnimator != null)
            {
                UpdateRealTimeCameraLookAt(sceneView);
            }
            PoseSceneOverlay.DrawSceneGUI(this, sceneView);
        }

        public void SetEditing(bool enable)
        {
            if (enable && m_targetAnimator == null)
            {
                EditorUtility.DisplayDialog("Avatar Pose Maker", "先にターゲットのアバターを選択してください。", "OK");
                return;
            }

            m_isEditing = enable;
            Tools.hidden = m_isEditing;

            if (m_isEditing)
            {
                EnsureInitializedForTarget();
            }

            SceneView.RepaintAll();
            Repaint();
        }

        public void SetTargetAnimator(Animator animator)
        {
            if (m_targetAnimator == animator && BoneInfos.Count > 0) return;

            m_targetAnimator = animator;
            m_selectedBone = null;
            RealTimeCameraLookAt = false;
            ClearAllPins();
            for (int i = 0; i < LimbPoleOffsets.Length; i++) LimbPoleOffsets[i] = 0f;

            BuildBoneList();

            if (m_targetAnimator != null)
            {
                m_initialPose = PoseDataUtility.CaptureSnapshot(m_targetAnimator, m_allBoneTransforms);
                HumanLimits.Initialize(m_targetAnimator);
                m_lookAtSolver.Initialize(m_targetAnimator);
                FootSoleOffset = PoseGroundSolver.EstimateFootSoleOffset(m_targetAnimator);
                AvatarExpressionWindow.SyncTargetIfOpen(m_targetAnimator);
                if (m_targetAnimator.isHuman)
                {
                    m_selectedBone = m_targetAnimator.GetBoneTransform(HumanBodyBones.RightHand)
                                     ?? m_targetAnimator.GetBoneTransform(HumanBodyBones.Hips);
                }
                else if (m_allBoneTransforms.Count > 0)
                {
                    m_selectedBone = m_allBoneTransforms[0];
                }
            }
            else
            {
                m_initialPose = null;
                HumanLimits.Dispose();
                m_lookAtSolver.Initialize(null);
                SetEditing(false);
            }

            SceneView.RepaintAll();
            Repaint();
        }

        public void SelectBone(Transform bone)
        {
            m_selectedBone = bone;
            SceneView.RepaintAll();
        }

        public void SetEditScope(BoneEditScope scope)
        {
            if (scope == BoneEditScope.HandFingers && !HasHandFingerBones) return;
            if (scope == BoneEditScope.FootToes && !HasFootToeBones) return;

            m_editScope = scope;

            if (!m_isEditing && m_targetAnimator != null)
            {
                SetEditing(true);
            }

            if (m_selectedBone == null || !IsTransformEditableInCurrentScope(m_selectedBone))
            {
                m_selectedBone = FindDefaultBoneForScope(scope);
            }

            SceneView.RepaintAll();
            Repaint();
        }

        public bool IsTransformEditableInCurrentScope(Transform bone)
        {
            if (bone == null) return false;
            for (int i = 0; i < BoneInfos.Count; i++)
            {
                var info = BoneInfos[i];
                if (info.Transform == bone)
                {
                    switch (m_editScope)
                    {
                        case BoneEditScope.HandFingers: return info.IsHandFinger;
                        case BoneEditScope.FootToes: return info.IsFootToe;
                        case BoneEditScope.Body:
                        default:
                            return !info.IsHandFinger && !info.IsFootToe;
                    }
                }
            }
            return m_editScope == BoneEditScope.Body;
        }

        private Transform FindDefaultBoneForScope(BoneEditScope scope)
        {
            if (m_targetAnimator == null) return null;

            if (scope == BoneEditScope.Body)
            {
                if (m_targetAnimator.isHuman)
                {
                    return m_targetAnimator.GetBoneTransform(HumanBodyBones.RightHand)
                           ?? m_targetAnimator.GetBoneTransform(HumanBodyBones.Hips);
                }
                return m_allBoneTransforms.Count > 0 ? m_allBoneTransforms[0] : null;
            }

            for (int i = 0; i < BoneInfos.Count; i++)
            {
                var info = BoneInfos[i];
                if (info.Transform == null) continue;
                if (scope == BoneEditScope.HandFingers && info.IsHandFinger)
                    return info.Transform;
                if (scope == BoneEditScope.FootToes && info.IsFootToe)
                    return info.Transform;
            }
            return null;
        }

        public void RecordAllBonesUndo(string undoName)
        {
            if (RealTimeCameraLookAt)
            {
                RealTimeCameraLookAt = false;
                m_lookAtSolver.ClearTrackingBase();
            }
            PoseDataUtility.RecordBonesUndo(m_allBoneTransforms, undoName);
        }

        public void TogglePin(IKPinTarget target)
        {
            if (TargetAnimator == null || !TargetAnimator.isHuman) return;

            int idx = (int)target;
            if (Pins[idx].IsPinned)
            {
                Pins[idx].IsPinned = false;
            }
            else if (PoseIKSolver.TryGetLimbByPinTarget(TargetAnimator, target, out _, out _, out Transform tip, out _))
            {
                Pins[idx] = new PinState
                {
                    IsPinned = true,
                    WorldPosition = tip.position,
                    WorldRotation = tip.rotation,
                    KeepRotation = true
                };
            }
            SceneView.RepaintAll();
        }

        public void ClearAllPins()
        {
            for (int i = 0; i < Pins.Length; i++)
            {
                Pins[i].IsPinned = false;
            }
        }

        public void ResetSelectedBone()
        {
            if (TargetAnimator == null || SelectedBone == null || m_initialPose == null) return;
            PoseDataUtility.ResetSingleBoneFromSnapshot(TargetAnimator, SelectedBone, m_initialPose);
            SceneView.RepaintAll();
        }

        public void ResetToInitialPose()
        {
            if (TargetAnimator == null || m_initialPose == null) return;
            SetRealTimeCameraLookAt(false);
            ClearAllPins();
            PoseDataUtility.ApplySnapshot(TargetAnimator, m_initialPose, m_allBoneTransforms, preferHumanPose: false, undoName: "Reset to Initial Pose");
            SceneView.RepaintAll();
        }

        public void MirrorCurrentPose()
        {
            if (TargetAnimator == null || !TargetAnimator.isHuman) return;
            SetRealTimeCameraLookAt(false);
            ClearAllPins();
            PoseDataUtility.MirrorPose(TargetAnimator, m_allBoneTransforms);
            TryAutoGround();
            SceneView.RepaintAll();
        }

        public void SnapFeetToGround(bool recordUndo = true)
        {
            if (TargetAnimator == null) return;
            PoseGroundSolver.SnapFeetToGround(
                TargetAnimator,
                GroundObject,
                GroundFootMode,
                GroundMoveTarget,
                FootSoleOffset,
                Pins,
                recordUndo);
            SceneView.RepaintAll();
        }

        public void TryAutoGround(Transform editedBone = null)
        {
            if (!AutoGroundOnPoseChange || TargetAnimator == null) return;

            // Skip auto-grounding while directly moving Hips or Avatar root so user can lift/lower freely
            if (editedBone != null)
            {
                Transform hips = TargetAnimator.isHuman ? TargetAnimator.GetBoneTransform(HumanBodyBones.Hips) : null;
                if (editedBone == hips || editedBone == TargetAnimator.transform || editedBone.parent == TargetAnimator.transform)
                    return;
            }

            PoseGroundSolver.SnapFeetToGround(
                TargetAnimator,
                GroundObject,
                GroundFootMode,
                GroundMoveTarget,
                FootSoleOffset,
                Pins,
                recordUndo: true);
        }

        public bool TryGetLookAtTargetPosition(SceneView sceneView, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            Camera cam = null;

            switch (LookAtSource)
            {
                case LookAtCameraSource.SceneViewCamera:
                    SceneView sv = sceneView != null ? sceneView : SceneView.lastActiveSceneView;
                    if (sv != null) cam = sv.camera;
                    break;
                case LookAtCameraSource.MainCamera:
                    cam = Camera.main;
                    break;
                case LookAtCameraSource.CustomCamera:
                    cam = CustomLookAtCamera;
                    break;
            }

            if (cam == null) return false;
            targetPos = cam.transform.position;
            return true;
        }

        public void ApplyCameraLookAtOnce(SceneView sceneView = null)
        {
            if (TargetAnimator == null || !TargetAnimator.isHuman) return;
            if (!TryGetLookAtTargetPosition(sceneView, out Vector3 targetPos))
            {
                EditorUtility.DisplayDialog("Avatar Pose Maker", "対象のカメラが見つかりません。カメラ設定を確認してください。", "OK");
                return;
            }

            if (RealTimeCameraLookAt)
            {
                SetRealTimeCameraLookAt(false);
            }

            RecordAllBonesUndo("Look At Camera");
            m_lookAtSolver.ApplyLookAt(
                TargetAnimator,
                targetPos,
                LookAtConfig,
                useTrackingBase: false,
                humanLimits: HumanLimits,
                enforceHumanLimits: EnforceHumanJointLimits,
                humanLimitScale: HumanJointLimitScale);
            EditorUtility.SetDirty(TargetAnimator);
            SceneView.RepaintAll();
        }

        public void SetRealTimeCameraLookAt(bool enable)
        {
            if (TargetAnimator == null || !TargetAnimator.isHuman)
            {
                RealTimeCameraLookAt = false;
                return;
            }

            if (RealTimeCameraLookAt == enable) return;

            RealTimeCameraLookAt = enable;
            if (RealTimeCameraLookAt)
            {
                PoseDataUtility.RecordBonesUndo(m_allBoneTransforms, "Real-Time Camera LookAt");
                m_lookAtSolver.CaptureTrackingBase();
                m_lookAtDirty = true;
                UpdateRealTimeCameraLookAt(SceneView.lastActiveSceneView);
            }
            else
            {
                m_lookAtSolver.ClearTrackingBase();
            }

            SceneView.RepaintAll();
            Repaint();
        }

        public void UpdateRealTimeCameraLookAt(SceneView sceneView)
        {
            if (!RealTimeCameraLookAt || TargetAnimator == null || !TargetAnimator.isHuman) return;
            if (!TryGetLookAtTargetPosition(sceneView, out Vector3 targetPos)) return;

            if (!m_lookAtDirty && (targetPos - m_lastLookAtTargetPos).sqrMagnitude < 1e-6f)
                return;

            m_lastLookAtTargetPos = targetPos;
            m_lookAtDirty = false;

            m_lookAtSolver.ApplyLookAt(
                TargetAnimator,
                targetPos,
                LookAtConfig,
                useTrackingBase: true,
                humanLimits: HumanLimits,
                enforceHumanLimits: EnforceHumanJointLimits,
                humanLimitScale: HumanJointLimitScale);
            EditorUtility.SetDirty(TargetAnimator);
        }

        private void BuildBoneList()
        {
            BoneInfos.Clear();
            m_allBoneTransforms.Clear();
            HasHandFingerBones = false;
            HasFootToeBones = false;

            if (m_targetAnimator == null) return;

            var registered = new HashSet<Transform>();
            var boneToInfo = new Dictionary<Transform, PoseBoneInfo>();

            Transform lHand = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.LeftHand) : null;
            Transform rHand = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.RightHand) : null;
            Transform lFoot = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.LeftFoot) : null;
            Transform rFoot = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.RightFoot) : null;
            Transform lToes = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.LeftToes) : null;
            Transform rToes = m_targetAnimator.isHuman ? m_targetAnimator.GetBoneTransform(HumanBodyBones.RightToes) : null;

            if (m_targetAnimator.isHuman)
            {
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    HumanBodyBones hb = (HumanBodyBones)i;
                    Transform t = m_targetAnimator.GetBoneTransform(hb);
                    if (t == null || !registered.Add(t)) continue;

                    bool isHandFinger = IsFingerBone(hb);
                    bool isFootToe = (hb == HumanBodyBones.LeftToes || hb == HumanBodyBones.RightToes);
                    if (isHandFinger) HasHandFingerBones = true;
                    if (isFootToe) HasFootToeBones = true;

                    var info = new PoseBoneInfo
                    {
                        Transform = t,
                        HumanBone = hb,
                        IsHumanoid = true,
                        IsHandFinger = isHandFinger,
                        IsFootToe = isFootToe,
                        IsExtra = false,
                        Color = GetHumanoidBoneColor(hb)
                    };
                    BoneInfos.Add(info);
                    m_allBoneTransforms.Add(t);
                    boneToInfo[t] = info;
                }
            }

            // Collect extra bones from SkinnedMeshRenderers (ears, tail, hair, skirt, individual toe/finger bones, or generic rig)
            var smrs = m_targetAnimator.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            foreach (var smr in smrs)
            {
                if (smr.bones == null) continue;
                foreach (Transform b in smr.bones)
                {
                    if (b == null || b == m_targetAnimator.transform || !registered.Add(b)) continue;
                    if (!b.IsChildOf(m_targetAnimator.transform)) continue;

                    bool isExtraFootToe = IsChildOfFootToe(b, lFoot, rFoot, lToes, rToes);
                    bool isExtraHandFinger = !isExtraFootToe && IsChildOfHand(b, lHand, rHand);

                    if (isExtraFootToe) HasFootToeBones = true;
                    if (isExtraHandFinger) HasHandFingerBones = true;

                    var info = new PoseBoneInfo
                    {
                        Transform = b,
                        HumanBone = HumanBodyBones.LastBone,
                        IsHumanoid = false,
                        IsHandFinger = isExtraHandFinger,
                        IsFootToe = isExtraFootToe,
                        IsExtra = m_targetAnimator.isHuman && !isExtraFootToe && !isExtraHandFinger,
                        Color = isExtraFootToe
                            ? new Color(0.95f, 0.78f, 0.35f, 0.95f)
                            : (isExtraHandFinger ? new Color(0.55f, 0.95f, 0.75f, 0.9f) : new Color(0.78f, 0.55f, 1.0f, 0.9f))
                    };
                    BoneInfos.Add(info);
                    m_allBoneTransforms.Add(b);
                    boneToInfo[b] = info;
                }
            }

            // Also scan direct/nested children under LeftToes/RightToes in case individual toe bones aren't bound in SMR.bones directly
            RegisterChildToeBones(lToes, registered, boneToInfo);
            RegisterChildToeBones(rToes, registered, boneToInfo);

            // Resolve parent links among collected bones for clean skeleton line rendering
            foreach (var info in BoneInfos)
            {
                Transform p = info.Transform.parent;
                while (p != null && p != m_targetAnimator.transform)
                {
                    if (boneToInfo.ContainsKey(p))
                    {
                        info.ParentBone = p;
                        break;
                    }
                    p = p.parent;
                }
            }

            // Reset edit scope if current scope has no bones on this avatar
            if (m_editScope == BoneEditScope.HandFingers && !HasHandFingerBones) m_editScope = BoneEditScope.Body;
            if (m_editScope == BoneEditScope.FootToes && !HasFootToeBones) m_editScope = BoneEditScope.Body;
        }

        private static bool IsChildOfHand(Transform b, Transform lHand, Transform rHand)
        {
            if (lHand != null && b != lHand && b.IsChildOf(lHand)) return true;
            if (rHand != null && b != rHand && b.IsChildOf(rHand)) return true;
            return false;
        }

        private static bool IsChildOfFootToe(Transform b, Transform lFoot, Transform rFoot, Transform lToes, Transform rToes)
        {
            if (lToes != null && b != lToes && b.IsChildOf(lToes)) return true;
            if (rToes != null && b != rToes && b.IsChildOf(rToes)) return true;

            bool underFoot = (lFoot != null && b != lFoot && b.IsChildOf(lFoot)) ||
                             (rFoot != null && b != rFoot && b.IsChildOf(rFoot));
            if (underFoot)
            {
                string lower = b.name.ToLowerInvariant();
                if (lower.Contains("toe") || b.name.Contains("指") || b.name.Contains("つま先"))
                    return true;
            }
            return false;
        }

        private void RegisterChildToeBones(Transform toeRoot, HashSet<Transform> registered, Dictionary<Transform, PoseBoneInfo> boneToInfo)
        {
            if (toeRoot == null) return;
            var children = toeRoot.GetComponentsInChildren<Transform>(true);
            foreach (Transform c in children)
            {
                if (c == null || c == toeRoot || !registered.Add(c)) continue;
                string lower = c.name.ToLowerInvariant();
                if (lower.Contains("end") && c.childCount == 0) continue;

                HasFootToeBones = true;
                var info = new PoseBoneInfo
                {
                    Transform = c,
                    HumanBone = HumanBodyBones.LastBone,
                    IsHumanoid = false,
                    IsHandFinger = false,
                    IsFootToe = true,
                    IsExtra = false,
                    Color = new Color(0.95f, 0.78f, 0.35f, 0.95f)
                };
                BoneInfos.Add(info);
                m_allBoneTransforms.Add(c);
                boneToInfo[c] = info;
            }
        }

        private static bool IsFingerBone(HumanBodyBones hb)
        {
            return hb >= HumanBodyBones.LeftThumbProximal && hb <= HumanBodyBones.RightLittleDistal;
        }

        private static Color GetHumanoidBoneColor(HumanBodyBones hb)
        {
            if (IsFingerBone(hb))
            {
                // Distinct high-contrast color per finger (Thumb, Index, Middle, Ring, Little)
                int offset = (hb <= HumanBodyBones.LeftLittleDistal)
                    ? (int)hb - (int)HumanBodyBones.LeftThumbProximal
                    : (int)hb - (int)HumanBodyBones.RightThumbProximal;
                int fingerGroup = offset / 3;
                switch (fingerGroup)
                {
                    case 0: return new Color(1.0f, 0.30f, 0.45f, 1.0f); // Thumb: bright rose-red
                    case 1: return new Color(1.0f, 0.90f, 0.15f, 1.0f); // Index: bright yellow
                    case 2: return new Color(0.15f, 0.92f, 1.0f, 1.0f); // Middle: bright cyan
                    case 3: return new Color(0.30f, 1.0f, 0.35f, 1.0f); // Ring: bright lime
                    default: return new Color(0.88f, 0.42f, 1.0f, 1.0f); // Little: bright magenta-violet
                }
            }

            switch (hb)
            {
                case HumanBodyBones.Hips:
                case HumanBodyBones.Spine:
                case HumanBodyBones.Chest:
                case HumanBodyBones.UpperChest:
                case HumanBodyBones.Neck:
                case HumanBodyBones.Head:
                    return new Color(0.35f, 0.95f, 1.0f, 0.95f);

                case HumanBodyBones.LeftShoulder:
                case HumanBodyBones.LeftUpperArm:
                case HumanBodyBones.LeftLowerArm:
                case HumanBodyBones.LeftHand:
                    return new Color(0.35f, 0.95f, 0.45f, 0.95f);

                case HumanBodyBones.RightShoulder:
                case HumanBodyBones.RightUpperArm:
                case HumanBodyBones.RightLowerArm:
                case HumanBodyBones.RightHand:
                    return new Color(0.35f, 0.65f, 1.0f, 0.95f);

                case HumanBodyBones.LeftUpperLeg:
                case HumanBodyBones.LeftLowerLeg:
                case HumanBodyBones.LeftFoot:
                case HumanBodyBones.LeftToes:
                    return new Color(0.75f, 0.95f, 0.35f, 0.95f);

                case HumanBodyBones.RightUpperLeg:
                case HumanBodyBones.RightLowerLeg:
                case HumanBodyBones.RightFoot:
                case HumanBodyBones.RightToes:
                    return new Color(0.45f, 0.85f, 0.95f, 0.95f);

                default:
                    return new Color(0.9f, 0.9f, 0.9f, 0.85f);
            }
        }

        private void OnGUI()
        {
            m_scrollPos = EditorGUILayout.BeginScrollView(m_scrollPos);

            DrawTargetSection();
            EditorGUILayout.Space(4);

            if (TargetAnimator == null)
            {
                EditorGUILayout.HelpBox(
                    "Hierarchy でアバター（Animator付き）を選択して「選択中のアバターをセット」を押すか、上の欄にドラッグ＆ドロップしてください。",
                    MessageType.Info);
                EditorGUILayout.EndScrollView();
                return;
            }

            DrawScopeSwitcherSection();
            EditorGUILayout.Space(4);

            if (m_editScope == BoneEditScope.HandFingers)
            {
                DrawHandFingersPanel();
                EditorGUILayout.Space(4);
                DrawSelectedBoneSection();
                EditorGUILayout.EndScrollView();
                return;
            }

            if (m_editScope == BoneEditScope.FootToes)
            {
                DrawFootToesPanel();
                EditorGUILayout.Space(4);
                DrawSelectedBoneSection();
                EditorGUILayout.EndScrollView();
                return;
            }

            DrawEditModeSection();
            EditorGUILayout.Space(4);

            DrawGroundSection();
            EditorGUILayout.Space(4);

            DrawLookAtSection();
            EditorGUILayout.Space(4);

            DrawIKSection();
            EditorGUILayout.Space(4);

            DrawSelectedBoneSection();
            EditorGUILayout.Space(4);

            DrawPoseActionsSection();
            EditorGUILayout.Space(4);

            DrawDisplaySection();
            EditorGUILayout.Space(4);

            DrawIOSection();

            EditorGUILayout.EndScrollView();
        }

        private void DrawScopeSwitcherSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("編集する部位 (切替中は他ボーンをロック)", EditorStyles.miniBoldLabel);

            EditorGUILayout.BeginHorizontal();
            DrawDimmedScopeButton("体ボーン", BoneEditScope.Body, enabled: true, tooltip: "通常の体ボーンを操作します（手指・足指は非表示）");
            DrawDimmedScopeButton(
                "手の形を編集",
                BoneEditScope.HandFingers,
                enabled: HasHandFingerBones,
                tooltip: HasHandFingerBones ? "他のボーンをロックして手の指だけ操作します" : "このアバターには手の指ボーンが見つかりません");
            DrawDimmedScopeButton(
                "足の指を編集",
                BoneEditScope.FootToes,
                enabled: HasFootToeBones,
                tooltip: HasFootToeBones ? "他のボーンをロックして足の指だけ操作します" : "このアバターには足の指ボーンが見つかりません");
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawDimmedScopeButton(string label, BoneEditScope scope, bool enabled, string tooltip)
        {
            Color prevBg = GUI.backgroundColor;
            Color prevCol = GUI.color;

            if (!enabled)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.28f);
            }
            else if (m_editScope == scope)
            {
                GUI.backgroundColor = new Color(1.0f, 0.78f, 0.25f);
            }

            using (new EditorGUI.DisabledScope(!enabled))
            {
                if (GUILayout.Button(new GUIContent(label, tooltip), GUILayout.Height(24)))
                {
                    SetEditScope(scope);
                }
            }

            GUI.backgroundColor = prevBg;
            GUI.color = prevCol;
        }

        private void DrawHandFingersPanel()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("手の形編集モード (他ボーン操作ロック中)", EditorStyles.boldLabel);
            if (GUILayout.Button("体に戻る", EditorStyles.miniButton, GUILayout.Width(64)))
            {
                SetEditScope(BoneEditScope.Body);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.HelpBox("SceneView 上では手の指ボーンだけが表示・操作できます（W: ひっぱる / E: 回す）。", MessageType.None);

            EditorGUI.BeginChangeCheck();
            BoneHandleSize = EditorGUILayout.Slider("ハンドルの大きさ", BoneHandleSize, 0.02f, 0.14f);
            if (EditorGUI.EndChangeCheck())
            {
                SceneView.RepaintAll();
            }

            // SceneView camera focus on Left / Right hand
            if (TargetAnimator.isHuman)
            {
                EditorGUILayout.BeginHorizontal();
                Transform lHand = TargetAnimator.GetBoneTransform(HumanBodyBones.LeftHand);
                Transform rHand = TargetAnimator.GetBoneTransform(HumanBodyBones.RightHand);
                using (new EditorGUI.DisabledScope(lHand == null))
                {
                    if (GUILayout.Button("左手にカメラを寄せる", EditorStyles.miniButton))
                        PoseHandFootHelper.FocusSceneViewOnTransform(lHand, 0.22f);
                }
                using (new EditorGUI.DisabledScope(rHand == null))
                {
                    if (GUILayout.Button("右手にカメラを寄せる", EditorStyles.miniButton))
                        PoseHandFootHelper.FocusSceneViewOnTransform(rHand, 0.22f);
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space(4);
                m_handSideSelection = (HandSideSelection)GUILayout.Toolbar((int)m_handSideSelection, new[] { "両手", "左手のみ", "右手のみ" });

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("ハンドシェイプ プリセット", EditorStyles.miniBoldLabel);

                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("パー", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Open);
                if (GUILayout.Button("自然", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Relaxed);
                if (GUILayout.Button("グー", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Fist);
                if (GUILayout.Button("ピース", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Peace);
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("指差し", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Point);
                if (GUILayout.Button("サムズアップ", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.ThumbsUp);
                if (GUILayout.Button("指鉄砲", EditorStyles.miniButton))
                    ApplyHandPresetUI(HandShapePreset.Gun);
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space(5);
                EditorGUILayout.LabelField("指ごとの曲げ (-1: 握り 〜 +1: 伸ばし)", EditorStyles.miniBoldLabel);

                int readSide = (m_handSideSelection == HandSideSelection.Right) ? 1 : 0;
                for (int f = 0; f < 5; f++)
                {
                    float current = PoseHandFootHelper.GetFingerCurl(TargetAnimator, readSide, f);
                    EditorGUI.BeginChangeCheck();
                    float next = EditorGUILayout.Slider(PoseHandFootHelper.FingerDisplayNames[f], current, -1f, 1f);
                    if (EditorGUI.EndChangeCheck())
                    {
                        PoseHandFootHelper.SetFingerCurl(TargetAnimator, m_allBoneTransforms, m_handSideSelection, f, next);
                        SceneView.RepaintAll();
                    }
                }

                float curSpread = PoseHandFootHelper.GetFingerSpread(TargetAnimator, readSide);
                EditorGUI.BeginChangeCheck();
                float nextSpread = EditorGUILayout.Slider("指の開き", curSpread, -1f, 1f);
                if (EditorGUI.EndChangeCheck())
                {
                    PoseHandFootHelper.SetHandSpread(TargetAnimator, m_allBoneTransforms, m_handSideSelection, nextSpread);
                    SceneView.RepaintAll();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void ApplyHandPresetUI(HandShapePreset preset)
        {
            PoseHandFootHelper.ApplyHandPreset(TargetAnimator, m_allBoneTransforms, m_handSideSelection, preset);
            SceneView.RepaintAll();
        }

        private void DrawFootToesPanel()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("足の指編集モード (他ボーン操作ロック中)", EditorStyles.boldLabel);
            if (GUILayout.Button("体に戻る", EditorStyles.miniButton, GUILayout.Width(64)))
            {
                SetEditScope(BoneEditScope.Body);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.HelpBox("SceneView 上では足の指ボーンだけが表示・操作できます（W: ひっぱる / E: 回す）。", MessageType.None);

            if (TargetAnimator.isHuman)
            {
                EditorGUILayout.BeginHorizontal();
                Transform lFoot = TargetAnimator.GetBoneTransform(HumanBodyBones.LeftToes) ?? TargetAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
                Transform rFoot = TargetAnimator.GetBoneTransform(HumanBodyBones.RightToes) ?? TargetAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
                using (new EditorGUI.DisabledScope(lFoot == null))
                {
                    if (GUILayout.Button("左足にカメラを寄せる", EditorStyles.miniButton))
                        PoseHandFootHelper.FocusSceneViewOnTransform(lFoot, 0.25f);
                }
                using (new EditorGUI.DisabledScope(rFoot == null))
                {
                    if (GUILayout.Button("右足にカメラを寄せる", EditorStyles.miniButton))
                        PoseHandFootHelper.FocusSceneViewOnTransform(rFoot, 0.25f);
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("足指の上下曲げ (-1: 下 〜 +1: 上)", EditorStyles.miniBoldLabel);

                if (TargetAnimator.GetBoneTransform(HumanBodyBones.LeftToes) != null)
                {
                    float curL = PoseHandFootHelper.GetToeCurl(TargetAnimator, 0);
                    EditorGUI.BeginChangeCheck();
                    float nextL = EditorGUILayout.Slider("左足の指", curL, -1f, 1f);
                    if (EditorGUI.EndChangeCheck())
                    {
                        PoseHandFootHelper.SetToeCurl(TargetAnimator, m_allBoneTransforms, 0, nextL);
                        SceneView.RepaintAll();
                    }
                }

                if (TargetAnimator.GetBoneTransform(HumanBodyBones.RightToes) != null)
                {
                    float curR = PoseHandFootHelper.GetToeCurl(TargetAnimator, 1);
                    EditorGUI.BeginChangeCheck();
                    float nextR = EditorGUILayout.Slider("右足の指", curR, -1f, 1f);
                    if (EditorGUI.EndChangeCheck())
                    {
                        PoseHandFootHelper.SetToeCurl(TargetAnimator, m_allBoneTransforms, 1, nextR);
                        SceneView.RepaintAll();
                    }
                }
            }

            // Individual toe bone quick buttons (helpful for avatars with 5-toe rigs)
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("検出された足指ボーン (クリックで選択)", EditorStyles.miniBoldLabel);
            for (int i = 0; i < BoneInfos.Count; i++)
            {
                var info = BoneInfos[i];
                if (!info.IsFootToe || info.Transform == null) continue;

                Color prev = GUI.backgroundColor;
                if (SelectedBone == info.Transform) GUI.backgroundColor = new Color(1.0f, 0.78f, 0.25f);
                if (GUILayout.Button(info.Transform.name, EditorStyles.miniButton))
                {
                    SelectBone(info.Transform);
                }
                GUI.backgroundColor = prev;
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawTargetSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("ターゲットアバター", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            Animator nextAnimator = (Animator)EditorGUILayout.ObjectField("Avatar", TargetAnimator, typeof(Animator), true);
            if (EditorGUI.EndChangeCheck())
            {
                SetTargetAnimator(nextAnimator);
            }

            EditorGUILayout.BeginHorizontal();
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
                        EditorUtility.DisplayDialog("Avatar Pose Maker", "選択中のオブジェクトまたは親に Animator が見つかりません。", "OK");
                    }
                }
            }

            if (TargetAnimator != null && GUILayout.Button("現在を初期ポーズに登録", GUILayout.Width(145)))
            {
                m_initialPose = PoseDataUtility.CaptureSnapshot(TargetAnimator, m_allBoneTransforms);
                m_lookAtSolver.Initialize(TargetAnimator);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(3);

            // Big Edit Toggle Button & Open Expression Tab Button
            EditorGUILayout.BeginHorizontal();
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = IsEditing ? new Color(0.45f, 0.95f, 0.55f) : new Color(0.75f, 0.85f, 1.0f);
            string editBtnLabel = IsEditing ? "● ポーズ編集中 (終了)" : "▶ ポーズ編集を開始";
            if (GUILayout.Button(editBtnLabel, GUILayout.Height(30)))
            {
                SetEditing(!IsEditing);
            }

            GUI.backgroundColor = new Color(1.0f, 0.85f, 0.55f);
            if (GUILayout.Button("表情タブを開く", GUILayout.Width(108), GUILayout.Height(30)))
            {
                AvatarExpressionWindow.OpenWithTarget(TargetAnimator);
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawEditModeSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("操作モード (SceneView ショートカット: W / E / R)", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            EditMode = (PoseEditMode)GUILayout.Toolbar((int)EditMode, new[] { "ひっぱる (IK)", "回す (FK)", "IK + 回転" });
            if (EditorGUI.EndChangeCheck())
            {
                SceneView.RepaintAll();
            }

            if (TargetAnimator.isHuman)
            {
                EditorGUILayout.Space(3);
                EditorGUILayout.LabelField("クイック選択", EditorStyles.miniBoldLabel);

                EditorGUILayout.BeginHorizontal();
                DrawQuickSelectButton("頭", HumanBodyBones.Head);
                DrawQuickSelectButton("胸", HumanBodyBones.Chest);
                DrawQuickSelectButton("腰 (Hips)", HumanBodyBones.Hips);
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.BeginHorizontal();
                DrawQuickSelectButton("左手", HumanBodyBones.LeftHand);
                DrawQuickSelectButton("右手", HumanBodyBones.RightHand);
                DrawQuickSelectButton("左足", HumanBodyBones.LeftFoot);
                DrawQuickSelectButton("右足", HumanBodyBones.RightFoot);
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawQuickSelectButton(string label, HumanBodyBones bone)
        {
            Transform t = TargetAnimator.GetBoneTransform(bone);
            using (new EditorGUI.DisabledScope(t == null))
            {
                Color prev = GUI.backgroundColor;
                if (SelectedBone == t && t != null)
                    GUI.backgroundColor = new Color(1.0f, 0.78f, 0.25f);

                if (GUILayout.Button(label, EditorStyles.miniButton))
                {
                    SelectBone(t);
                }
                GUI.backgroundColor = prev;
            }
        }

        private void DrawGroundSection()
        {
            m_foldGround = EditorGUILayout.Foldout(m_foldGround, "足の接地 (オブジェクトに合わせて体を移動)", true, EditorStyles.foldoutHeader);
            if (!m_foldGround) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            GroundObject = (GameObject)EditorGUILayout.ObjectField("接地オブジェクト", GroundObject, typeof(GameObject), true);
            if (GUILayout.Button("選択をセット", GUILayout.Width(82)))
            {
                if (Selection.activeGameObject != null && Selection.activeGameObject != TargetAnimator.gameObject)
                {
                    GroundObject = Selection.activeGameObject;
                }
            }
            EditorGUILayout.EndHorizontal();

            if (GroundObject == null)
            {
                EditorGUILayout.HelpBox("未設定の場合はワールドの Y = 0 に接地します。床・ステージ・ベンチ等をセットしてください。", MessageType.None);
            }

            GroundFootMode = (GroundFootMode)EditorGUILayout.EnumPopup("接地基準の足", GroundFootMode);
            GroundMoveTarget = (GroundMoveTarget)EditorGUILayout.EnumPopup("動かす対象", GroundMoveTarget);

            EditorGUILayout.BeginHorizontal();
            FootSoleOffset = EditorGUILayout.Slider("靴底オフセット (m)", FootSoleOffset, -0.1f, 0.25f);
            if (GUILayout.Button("自動推定", GUILayout.Width(64)))
            {
                FootSoleOffset = PoseGroundSolver.EstimateFootSoleOffset(TargetAnimator);
            }
            EditorGUILayout.EndHorizontal();

            AutoGroundOnPoseChange = EditorGUILayout.Toggle("ポーズ変更時に自動で接地", AutoGroundOnPoseChange);

            EditorGUILayout.Space(3);
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.55f, 0.92f, 0.72f);
            if (GUILayout.Button("足をオブジェクトに接地", GUILayout.Height(26)))
            {
                SnapFeetToGround(recordUndo: true);
            }
            GUI.backgroundColor = prevBg;

            EditorGUILayout.EndVertical();
        }

        private void DrawLookAtSection()
        {
            if (!TargetAnimator.isHuman) return;

            m_foldLookAt = EditorGUILayout.Foldout(m_foldLookAt, "カメラ目線 (顔・視線のみ追従)", true, EditorStyles.foldoutHeader);
            if (!m_foldLookAt) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUI.BeginChangeCheck();
            LookAtSource = (LookAtCameraSource)EditorGUILayout.EnumPopup("対象カメラ", LookAtSource);
            if (LookAtSource == LookAtCameraSource.CustomCamera)
            {
                CustomLookAtCamera = (Camera)EditorGUILayout.ObjectField("Camera", CustomLookAtCamera, typeof(Camera), true);
            }

            LookAtConfig.Weight = EditorGUILayout.Slider("目線の強さ", LookAtConfig.Weight, 0f, 1f);
            LookAtConfig.HeadTiltDeg = EditorGUILayout.Slider("首のかしげ (°)", LookAtConfig.HeadTiltDeg, -30f, 30f);
            LookAtConfig.IncludeEyes = EditorGUILayout.Toggle("瞳 (目ボーン) も向ける", LookAtConfig.IncludeEyes);

            if (EditorGUI.EndChangeCheck() && RealTimeCameraLookAt)
            {
                m_lookAtDirty = true;
                UpdateRealTimeCameraLookAt(SceneView.lastActiveSceneView);
                SceneView.RepaintAll();
            }

            EditorGUILayout.Space(3);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("カメラ目線を適用", GUILayout.Height(24)))
            {
                ApplyCameraLookAtOnce();
            }

            Color prevBg = GUI.backgroundColor;
            if (RealTimeCameraLookAt) GUI.backgroundColor = new Color(0.45f, 0.92f, 1.0f);
            if (GUILayout.Button(RealTimeCameraLookAt ? "● リアルタイム追従中" : "リアルタイム追従", GUILayout.Height(24)))
            {
                SetRealTimeCameraLookAt(!RealTimeCameraLookAt);
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawIKSection()
        {
            m_foldIK = EditorGUILayout.Foldout(m_foldIK, "IK・関節可動域・ピン留め設定", true, EditorStyles.foldoutHeader);
            if (!m_foldIK) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            if (TargetAnimator.isHuman)
            {
                EnforceHumanJointLimits = EditorGUILayout.Toggle("人間の関節可動域で制限", EnforceHumanJointLimits);
                using (new EditorGUI.DisabledScope(!EnforceHumanJointLimits))
                {
                    HumanJointLimitScale = EditorGUILayout.Slider("可動域スケール (標準 1.0)", HumanJointLimitScale, 0.6f, 1.1f);
                }
                EditorGUILayout.Space(2);
            }

            UseTwoBoneIKForLimbs = EditorGUILayout.Toggle("手足に 2ボーン IK を使用", UseTwoBoneIKForLimbs);
            PreserveTipRotationOnPull = EditorGUILayout.Toggle("引っ張り時に先端の向きを維持", PreserveTipRotationOnPull);
            CCDChainLength = EditorGUILayout.IntSlider("多関節引っ張り数 (CCD)", CCDChainLength, 1, 6);

            if (TargetAnimator.isHuman)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("手足のピン留め (腰を下げてしゃがむ等に便利)", EditorStyles.miniBoldLabel);

                EditorGUILayout.BeginHorizontal();
                DrawPinButton("左手 固定", IKPinTarget.LeftHand);
                DrawPinButton("右手 固定", IKPinTarget.RightHand);
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.BeginHorizontal();
                DrawPinButton("左足 固定", IKPinTarget.LeftFoot);
                DrawPinButton("右足 固定", IKPinTarget.RightFoot);
                EditorGUILayout.EndHorizontal();

                if (GUILayout.Button("ピン留めをすべて解除", EditorStyles.miniButton))
                {
                    ClearAllPins();
                    SceneView.RepaintAll();
                }

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("肘・膝の向き微調整 (ポール回転)", EditorStyles.miniBoldLabel);
                DrawPoleSlider("左肘", IKPinTarget.LeftHand);
                DrawPoleSlider("右肘", IKPinTarget.RightHand);
                DrawPoleSlider("左膝", IKPinTarget.LeftFoot);
                DrawPoleSlider("右膝", IKPinTarget.RightFoot);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawPinButton(string label, IKPinTarget target)
        {
            bool pinned = Pins[(int)target].IsPinned;
            Color prev = GUI.backgroundColor;
            if (pinned) GUI.backgroundColor = new Color(1.0f, 0.35f, 0.78f);

            if (GUILayout.Button(pinned ? "● " + label : label))
            {
                TogglePin(target);
            }
            GUI.backgroundColor = prev;
        }

        private void DrawPoleSlider(string label, IKPinTarget target)
        {
            int idx = (int)target;
            EditorGUI.BeginChangeCheck();
            float newVal = EditorGUILayout.Slider(label, LimbPoleOffsets[idx], -180f, 180f);
            if (EditorGUI.EndChangeCheck())
            {
                LimbPoleOffsets[idx] = newVal;
                if (PoseIKSolver.TryGetLimbByPinTarget(TargetAnimator, target, out _, out _, out Transform tip, out _))
                {
                    RecordAllBonesUndo("Adjust Limb Pole Angle");
                    Vector3 targetPos = Pins[idx].IsPinned ? Pins[idx].WorldPosition : tip.position;
                    PoseIKSolver.SolveLimbIK(
                        TargetAnimator,
                        target,
                        targetPos,
                        newVal,
                        preserveTipWorldRotation: true,
                        humanLimits: HumanLimits,
                        enforceHumanLimits: EnforceHumanJointLimits,
                        humanLimitScale: HumanJointLimitScale);
                    SceneView.RepaintAll();
                }
            }
        }

        private void DrawSelectedBoneSection()
        {
            m_foldBone = EditorGUILayout.Foldout(m_foldBone, "選択中のボーン", true, EditorStyles.foldoutHeader);
            if (!m_foldBone) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            if (SelectedBone == null)
            {
                EditorGUILayout.LabelField("SceneView 上のボーンをクリックしてください。", EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.LabelField(SelectedBone.name, EditorStyles.boldLabel);

                EditorGUILayout.BeginHorizontal();
                bool canSelectParent = SelectedBone.parent != null &&
                                       SelectedBone.parent != TargetAnimator.transform &&
                                       IsTransformEditableInCurrentScope(SelectedBone.parent);
                using (new EditorGUI.DisabledScope(!canSelectParent))
                {
                    if (GUILayout.Button("▲ 親ボーン", EditorStyles.miniButton))
                    {
                        SelectBone(SelectedBone.parent);
                    }
                }
                bool canSelectChild = SelectedBone.childCount > 0 &&
                                      IsTransformEditableInCurrentScope(SelectedBone.GetChild(0));
                using (new EditorGUI.DisabledScope(!canSelectChild))
                {
                    if (GUILayout.Button("▼ 子ボーン", EditorStyles.miniButton))
                    {
                        SelectBone(SelectedBone.GetChild(0));
                    }
                }
                if (GUILayout.Button("このボーンを戻す", EditorStyles.miniButton))
                {
                    ResetSelectedBone();
                }
                EditorGUILayout.EndHorizontal();

                EditorGUI.BeginChangeCheck();
                Vector3 euler = SelectedBone.localEulerAngles;
                euler.x = NormalizeAngle(euler.x);
                euler.y = NormalizeAngle(euler.y);
                euler.z = NormalizeAngle(euler.z);
                Vector3 newEuler = EditorGUILayout.Vector3Field("Local Rotation", euler);
                if (EditorGUI.EndChangeCheck())
                {
                    RecordAllBonesUndo("Rotate Bone Inspector");
                    SelectedBone.localEulerAngles = newEuler;
                    Transform hips = TargetAnimator.isHuman ? TargetAnimator.GetBoneTransform(HumanBodyBones.Hips) : null;
                    if (EnforceHumanJointLimits && HumanLimits.IsValid && SelectedBone != hips && SelectedBone != TargetAnimator.transform)
                    {
                        HumanLimits.EnforceStrictHumanLimits(HumanJointLimitScale, preserveHipsTransform: true);
                    }
                    TryAutoGround(SelectedBone);
                    SceneView.RepaintAll();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawPoseActionsSection()
        {
            m_foldPoseActions = EditorGUILayout.Foldout(m_foldPoseActions, "ポーズ操作 (リセット・左右対称)", true, EditorStyles.foldoutHeader);
            if (!m_foldPoseActions) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("初期ポーズに戻す"))
            {
                ResetToInitialPose();
            }
            using (new EditorGUI.DisabledScope(!TargetAnimator.isHuman))
            {
                if (GUILayout.Button("Tポーズにする"))
                {
                    ClearAllPins();
                    PoseDataUtility.ResetToTPose(TargetAnimator, m_allBoneTransforms, m_initialPose);
                    TryAutoGround();
                    SceneView.RepaintAll();
                }
            }
            EditorGUILayout.EndHorizontal();

            if (TargetAnimator.isHuman)
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("左右反転 (ミラー)"))
                {
                    MirrorCurrentPose();
                }
                if (GUILayout.Button("左 → 右 コピー"))
                {
                    ClearAllPins();
                    PoseDataUtility.CopySide(TargetAnimator, m_allBoneTransforms, leftToRight: true);
                    TryAutoGround();
                    SceneView.RepaintAll();
                }
                if (GUILayout.Button("右 → 左 コピー"))
                {
                    ClearAllPins();
                    PoseDataUtility.CopySide(TargetAnimator, m_allBoneTransforms, leftToRight: false);
                    TryAutoGround();
                    SceneView.RepaintAll();
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawDisplaySection()
        {
            m_foldDisplay = EditorGUILayout.Foldout(m_foldDisplay, "表示設定", true, EditorStyles.foldoutHeader);
            if (!m_foldDisplay) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUI.BeginChangeCheck();
            ShowSkeleton = EditorGUILayout.Toggle("スケルトンを表示", ShowSkeleton);
            ShowExtraBones = EditorGUILayout.Toggle("追加ボーンを表示 (耳・尻尾・髪等)", ShowExtraBones);
            UseLocalRotationSpace = EditorGUILayout.Toggle("移動ハンドルをローカル軸にする", UseLocalRotationSpace);
            BoneHandleSize = EditorGUILayout.Slider("関節ドットの大きさ", BoneHandleSize, 0.02f, 0.12f);
            if (EditorGUI.EndChangeCheck())
            {
                SceneView.RepaintAll();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawIOSection()
        {
            m_foldIO = EditorGUILayout.Foldout(m_foldIO, "保存・読み込み (.anim / JSON)", true, EditorStyles.foldoutHeader);
            if (!m_foldIO) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            if (GUILayout.Button("AnimationClip (.anim) として書き出し"))
            {
                PoseDataUtility.ExportAnimationClip(TargetAnimator, m_allBoneTransforms);
            }

            EditorGUILayout.BeginHorizontal();
            m_clipToImport = (AnimationClip)EditorGUILayout.ObjectField(m_clipToImport, typeof(AnimationClip), false);
            using (new EditorGUI.DisabledScope(m_clipToImport == null))
            {
                if (GUILayout.Button(".anim 読込", GUILayout.Width(80)))
                {
                    ClearAllPins();
                    PoseDataUtility.ImportAnimationClip(TargetAnimator, m_clipToImport, m_allBoneTransforms);
                    TryAutoGround();
                    SceneView.RepaintAll();
                }
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("ポーズ JSON 保存"))
            {
                PoseDataUtility.ExportPoseJson(TargetAnimator, m_allBoneTransforms);
            }
            if (GUILayout.Button("ポーズ JSON 読込"))
            {
                ClearAllPins();
                if (PoseDataUtility.ImportPoseJson(TargetAnimator, m_allBoneTransforms, crossAvatarHumanPose: false))
                {
                    TryAutoGround();
                }
                SceneView.RepaintAll();
            }
            EditorGUILayout.EndHorizontal();

            if (TargetAnimator.isHuman)
            {
                if (GUILayout.Button("別アバターの JSON ポーズを HumanPose で読込", EditorStyles.miniButton))
                {
                    ClearAllPins();
                    if (PoseDataUtility.ImportPoseJson(TargetAnimator, m_allBoneTransforms, crossAvatarHumanPose: true))
                    {
                        TryAutoGround();
                    }
                    SceneView.RepaintAll();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private static float NormalizeAngle(float angle)
        {
            angle %= 360f;
            if (angle > 180f) angle -= 360f;
            if (angle < -180f) angle += 360f;
            return angle;
        }
    }
}
