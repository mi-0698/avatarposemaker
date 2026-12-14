using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    public enum HandSideSelection
    {
        Both = 0,
        Left = 1,
        Right = 2
    }

    public enum HandShapePreset
    {
        Open,
        Relaxed,
        Fist,
        Peace,
        Point,
        ThumbsUp,
        Gun
    }

    /// <summary>
    /// Rig-independent hand finger & foot toe posing helper using Unity's Humanoid Muscle system.
    /// Allows quick hand-shape presets and per-finger curl/spread sliders alongside direct SceneView bone editing.
    /// </summary>
    public static class PoseHandFootHelper
    {
        private static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Little" };
        public static readonly string[] FingerDisplayNames = { "親指", "人差し指", "中指", "薬指", "小指" };

        private static int[,,] s_fingerStretchIndices; // [side: 0=L,1=R][finger: 0..4][phalanx: 0..2]
        private static int[,] s_fingerSpreadIndices;   // [side: 0=L,1=R][finger: 0..4]
        private static int[] s_toeIndices;             // [side: 0=L,1=R]

        private static void EnsureIndices()
        {
            if (s_fingerStretchIndices != null) return;

            s_fingerStretchIndices = new int[2, 5, 3];
            s_fingerSpreadIndices = new int[2, 5];
            s_toeIndices = new int[2] { -1, -1 };

            for (int s = 0; s < 2; s++)
            {
                for (int f = 0; f < 5; f++)
                {
                    s_fingerSpreadIndices[s, f] = -1;
                    for (int p = 0; p < 3; p++)
                        s_fingerStretchIndices[s, f, p] = -1;
                }
            }

            string[] names = HumanTrait.MuscleName;
            for (int i = 0; i < names.Length; i++)
            {
                string n = names[i];
                if (n == "Left Toes Up-Down") { s_toeIndices[0] = i; continue; }
                if (n == "Right Toes Up-Down") { s_toeIndices[1] = i; continue; }

                int side = -1;
                string rest = null;
                if (n.StartsWith("LeftHand.", StringComparison.Ordinal))
                {
                    side = 0;
                    rest = n.Substring(9);
                }
                else if (n.StartsWith("RightHand.", StringComparison.Ordinal))
                {
                    side = 1;
                    rest = n.Substring(10);
                }

                if (side < 0 || rest == null) continue;

                for (int f = 0; f < 5; f++)
                {
                    string fn = FingerNames[f];
                    if (!rest.StartsWith(fn + ".", StringComparison.Ordinal)) continue;

                    if (rest.EndsWith("1 Stretched", StringComparison.Ordinal)) s_fingerStretchIndices[side, f, 0] = i;
                    else if (rest.EndsWith("2 Stretched", StringComparison.Ordinal)) s_fingerStretchIndices[side, f, 1] = i;
                    else if (rest.EndsWith("3 Stretched", StringComparison.Ordinal)) s_fingerStretchIndices[side, f, 2] = i;
                    else if (rest.EndsWith("Spread", StringComparison.Ordinal)) s_fingerSpreadIndices[side, f] = i;
                    break;
                }
            }
        }

        public static float GetFingerCurl(Animator animator, int side, int fingerIndex)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return 0f;
            EnsureIndices();

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null) return 0f;

                float sum = 0f;
                int count = 0;
                for (int p = 0; p < 3; p++)
                {
                    int idx = s_fingerStretchIndices[side, fingerIndex, p];
                    if (idx >= 0 && idx < pose.muscles.Length)
                    {
                        sum += pose.muscles[idx];
                        count++;
                    }
                }
                return count > 0 ? sum / count : 0f;
            }
        }

        public static float GetFingerSpread(Animator animator, int side)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return 0f;
            EnsureIndices();

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null) return 0f;

                float sum = 0f;
                int count = 0;
                for (int f = 0; f < 5; f++)
                {
                    int idx = s_fingerSpreadIndices[side, f];
                    if (idx >= 0 && idx < pose.muscles.Length)
                    {
                        sum += pose.muscles[idx];
                        count++;
                    }
                }
                return count > 0 ? sum / count : 0f;
            }
        }

        public static void SetFingerCurl(Animator animator, IList<Transform> undoBones, HandSideSelection sideSelection, int fingerIndex, float stretchValue)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;
            EnsureIndices();

            Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 hipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion hipsRot = hips != null ? hips.rotation : Quaternion.identity;

            PoseDataUtility.RecordBonesUndo(undoBones, "Adjust Finger Curl");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null) return;

                float clamped = Mathf.Clamp(stretchValue, -1f, 1f);
                ApplySideAction(sideSelection, side =>
                {
                    for (int p = 0; p < 3; p++)
                    {
                        int idx = s_fingerStretchIndices[side, fingerIndex, p];
                        if (idx >= 0 && idx < pose.muscles.Length)
                            pose.muscles[idx] = clamped;
                    }
                });

                handler.SetHumanPose(ref pose);
            }

            if (hips != null)
            {
                hips.position = hipsPos;
                hips.rotation = hipsRot;
            }
            EditorUtility.SetDirty(animator);
        }

        public static void SetHandSpread(Animator animator, IList<Transform> undoBones, HandSideSelection sideSelection, float spreadValue)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;
            EnsureIndices();

            Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 hipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion hipsRot = hips != null ? hips.rotation : Quaternion.identity;

            PoseDataUtility.RecordBonesUndo(undoBones, "Adjust Finger Spread");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null) return;

                float clamped = Mathf.Clamp(spreadValue, -1f, 1f);
                ApplySideAction(sideSelection, side =>
                {
                    for (int f = 0; f < 5; f++)
                    {
                        int idx = s_fingerSpreadIndices[side, f];
                        if (idx >= 0 && idx < pose.muscles.Length)
                            pose.muscles[idx] = clamped;
                    }
                });

                handler.SetHumanPose(ref pose);
            }

            if (hips != null)
            {
                hips.position = hipsPos;
                hips.rotation = hipsRot;
            }
            EditorUtility.SetDirty(animator);
        }

        public static void ApplyHandPreset(Animator animator, IList<Transform> undoBones, HandSideSelection sideSelection, HandShapePreset preset)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;
            EnsureIndices();

            // Stretch values: +1 = straight/open, -1 = curled/fist
            float[] curls;
            float spread = 0f;

            switch (preset)
            {
                case HandShapePreset.Open:
                    curls = new[] { 0.85f, 0.95f, 0.95f, 0.95f, 0.95f };
                    spread = 0.65f;
                    break;
                case HandShapePreset.Relaxed:
                    curls = new[] { 0.25f, 0.25f, 0.15f, 0.05f, -0.05f };
                    spread = 0.1f;
                    break;
                case HandShapePreset.Fist:
                    curls = new[] { -0.55f, -0.95f, -0.95f, -0.95f, -0.95f };
                    spread = -0.4f;
                    break;
                case HandShapePreset.Peace:
                    curls = new[] { -0.55f, 0.95f, 0.95f, -0.92f, -0.92f };
                    spread = 0.55f;
                    break;
                case HandShapePreset.Point:
                    curls = new[] { -0.45f, 0.95f, -0.92f, -0.92f, -0.92f };
                    spread = 0.0f;
                    break;
                case HandShapePreset.ThumbsUp:
                    curls = new[] { 0.90f, -0.92f, -0.92f, -0.92f, -0.92f };
                    spread = 0.2f;
                    break;
                case HandShapePreset.Gun:
                    curls = new[] { 0.85f, 0.95f, -0.92f, -0.92f, -0.92f };
                    spread = 0.15f;
                    break;
                default:
                    return;
            }

            Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 hipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion hipsRot = hips != null ? hips.rotation : Quaternion.identity;

            PoseDataUtility.RecordBonesUndo(undoBones, "Apply Hand Shape Preset");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null) return;

                ApplySideAction(sideSelection, side =>
                {
                    for (int f = 0; f < 5; f++)
                    {
                        for (int p = 0; p < 3; p++)
                        {
                            int idx = s_fingerStretchIndices[side, f, p];
                            if (idx >= 0 && idx < pose.muscles.Length)
                                pose.muscles[idx] = curls[f];
                        }
                        int spIdx = s_fingerSpreadIndices[side, f];
                        if (spIdx >= 0 && spIdx < pose.muscles.Length)
                            pose.muscles[spIdx] = spread;
                    }
                });

                handler.SetHumanPose(ref pose);
            }

            if (hips != null)
            {
                hips.position = hipsPos;
                hips.rotation = hipsRot;
            }
            EditorUtility.SetDirty(animator);
        }

        public static float GetToeCurl(Animator animator, int side)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return 0f;
            EnsureIndices();
            int idx = s_toeIndices[side];
            if (idx < 0) return 0f;

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null || idx >= pose.muscles.Length) return 0f;
                return pose.muscles[idx];
            }
        }

        public static void SetToeCurl(Animator animator, IList<Transform> undoBones, int side, float value)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;
            EnsureIndices();
            int idx = s_toeIndices[side];
            if (idx < 0) return;

            Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 hipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion hipsRot = hips != null ? hips.rotation : Quaternion.identity;

            PoseDataUtility.RecordBonesUndo(undoBones, "Adjust Foot Toes");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                if (pose.muscles == null || idx >= pose.muscles.Length) return;

                pose.muscles[idx] = Mathf.Clamp(value, -1f, 1f);
                handler.SetHumanPose(ref pose);
            }

            if (hips != null)
            {
                hips.position = hipsPos;
                hips.rotation = hipsRot;
            }
            EditorUtility.SetDirty(animator);
        }

        public static void FocusSceneViewOnTransform(Transform target, float size = 0.22f)
        {
            if (target == null) return;
            SceneView sv = SceneView.lastActiveSceneView;
            if (sv != null)
            {
                sv.Frame(new Bounds(target.position, Vector3.one * size), false);
            }
        }

        private static void ApplySideAction(HandSideSelection sideSelection, Action<int> action)
        {
            if (sideSelection == HandSideSelection.Both || sideSelection == HandSideSelection.Left)
                action(0);
            if (sideSelection == HandSideSelection.Both || sideSelection == HandSideSelection.Right)
                action(1);
        }
    }
}
