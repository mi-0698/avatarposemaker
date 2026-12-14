using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    [Serializable]
    public class BoneTransformSnapshot
    {
        public string RelativePath;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;
    }

    [Serializable]
    public class PoseSnapshot
    {
        public string AvatarName;
        public bool HasHumanPose;
        public Vector3 BodyPosition;
        public Quaternion BodyRotation;
        public float[] Muscles;
        public List<BoneTransformSnapshot> BoneTransforms = new List<BoneTransformSnapshot>();
    }

    /// <summary>
    /// Utilities for capturing/restoring poses, T-Pose reset, Humanoid muscle mirroring,
    /// JSON pose export/import (cross-avatar compatible), and AnimationClip (.anim) export/import.
    /// </summary>
    public static class PoseDataUtility
    {
        private static Dictionary<int, int> s_leftToRightMuscleMap;
        private static List<int> s_centerMirrorMuscleIndices;

        private static void EnsureMuscleMaps()
        {
            if (s_leftToRightMuscleMap != null) return;

            s_leftToRightMuscleMap = new Dictionary<int, int>();
            s_centerMirrorMuscleIndices = new List<int>();

            string[] names = HumanTrait.MuscleName;
            var nameToIndex = new Dictionary<string, int>(names.Length);
            for (int i = 0; i < names.Length; i++)
            {
                nameToIndex[names[i]] = i;
            }

            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (name.StartsWith("Left ", StringComparison.Ordinal))
                {
                    string rightName = "Right " + name.Substring(5);
                    if (nameToIndex.TryGetValue(rightName, out int rightIdx))
                    {
                        s_leftToRightMuscleMap[i] = rightIdx;
                    }
                }
                else if (name.StartsWith("LeftHand.", StringComparison.Ordinal))
                {
                    string rightName = "RightHand." + name.Substring(9);
                    if (nameToIndex.TryGetValue(rightName, out int rightIdx))
                    {
                        s_leftToRightMuscleMap[i] = rightIdx;
                    }
                }
                else if (!name.StartsWith("Right ", StringComparison.Ordinal) &&
                         !name.StartsWith("RightHand.", StringComparison.Ordinal))
                {
                    // Center muscles (Spine, Chest, UpperChest, Neck, Head, Jaw)
                    if (name.IndexOf("Left-Right", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("Twist", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        s_centerMirrorMuscleIndices.Add(i);
                    }
                }
            }
        }

        public static string GetRelativePath(Transform root, Transform target)
        {
            if (root == null || target == null || root == target) return "";
            var stack = new Stack<string>();
            Transform current = target;
            while (current != null && current != root)
            {
                stack.Push(current.name);
                current = current.parent;
            }
            if (current != root) return "";
            return string.Join("/", stack);
        }

        public static PoseSnapshot CaptureSnapshot(Animator animator, IList<Transform> bones)
        {
            if (animator == null) return null;

            var snapshot = new PoseSnapshot
            {
                AvatarName = animator.gameObject.name,
                HasHumanPose = false
            };

            if (animator.isHuman && animator.avatar != null)
            {
                using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
                {
                    var humanPose = new HumanPose();
                    handler.GetHumanPose(ref humanPose);
                    snapshot.HasHumanPose = true;
                    snapshot.BodyPosition = humanPose.bodyPosition;
                    snapshot.BodyRotation = humanPose.bodyRotation;
                    snapshot.Muscles = humanPose.muscles != null ? (float[])humanPose.muscles.Clone() : null;
                }
            }

            if (bones != null)
            {
                var seen = new HashSet<Transform>();
                foreach (Transform bone in bones)
                {
                    if (bone == null || !seen.Add(bone)) continue;
                    string path = GetRelativePath(animator.transform, bone);
                    if (string.IsNullOrEmpty(path)) continue;

                    snapshot.BoneTransforms.Add(new BoneTransformSnapshot
                    {
                        RelativePath = path,
                        LocalPosition = bone.localPosition,
                        LocalRotation = bone.localRotation,
                        LocalScale = bone.localScale
                    });
                }
            }

            return snapshot;
        }

        public static void ApplySnapshot(Animator animator, PoseSnapshot snapshot, IList<Transform> allBonesForUndo, bool preferHumanPose = false, string undoName = "Apply Pose")
        {
            if (animator == null || snapshot == null) return;

            RecordBonesUndo(allBonesForUndo, undoName);

            bool appliedHuman = false;
            if (preferHumanPose && snapshot.HasHumanPose && animator.isHuman && animator.avatar != null && snapshot.Muscles != null)
            {
                using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
                {
                    var humanPose = new HumanPose
                    {
                        bodyPosition = snapshot.BodyPosition,
                        bodyRotation = snapshot.BodyRotation,
                        muscles = (float[])snapshot.Muscles.Clone()
                    };
                    handler.SetHumanPose(ref humanPose);
                    appliedHuman = true;
                }
            }

            // Apply matching Transform paths (exact restoration for same avatar, or extra bones like ears/tail)
            if (!appliedHuman && snapshot.BoneTransforms != null && snapshot.BoneTransforms.Count > 0)
            {
                int matchedCount = 0;
                foreach (var b in snapshot.BoneTransforms)
                {
                    Transform t = animator.transform.Find(b.RelativePath);
                    if (t != null)
                    {
                        t.localPosition = b.LocalPosition;
                        t.localRotation = b.LocalRotation;
                        t.localScale = b.LocalScale;
                        matchedCount++;
                    }
                }

                // Fallback to HumanPose if this snapshot came from a different avatar rig
                if (matchedCount == 0 && snapshot.HasHumanPose && animator.isHuman && animator.avatar != null && snapshot.Muscles != null)
                {
                    using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
                    {
                        var humanPose = new HumanPose
                        {
                            bodyPosition = snapshot.BodyPosition,
                            bodyRotation = snapshot.BodyRotation,
                            muscles = (float[])snapshot.Muscles.Clone()
                        };
                        handler.SetHumanPose(ref humanPose);
                    }
                }
            }
        }

        public static void ResetSingleBoneFromSnapshot(Animator animator, Transform bone, PoseSnapshot initialSnapshot, string undoName = "Reset Bone")
        {
            if (animator == null || bone == null || initialSnapshot == null) return;

            string path = GetRelativePath(animator.transform, bone);
            foreach (var b in initialSnapshot.BoneTransforms)
            {
                if (b.RelativePath == path)
                {
                    Undo.RecordObject(bone, undoName);
                    bone.localPosition = b.LocalPosition;
                    bone.localRotation = b.LocalRotation;
                    bone.localScale = b.LocalScale;
                    return;
                }
            }
        }

        public static void ResetToTPose(Animator animator, IList<Transform> allBonesForUndo, PoseSnapshot initialSnapshot = null)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;

            RecordBonesUndo(allBonesForUndo, "Reset to T-Pose");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var humanPose = new HumanPose();
                handler.GetHumanPose(ref humanPose);

                if (humanPose.muscles != null)
                {
                    for (int i = 0; i < humanPose.muscles.Length; i++)
                    {
                        humanPose.muscles[i] = 0f;
                    }
                }

                if (initialSnapshot != null && initialSnapshot.HasHumanPose)
                {
                    humanPose.bodyPosition = new Vector3(0f, initialSnapshot.BodyPosition.y, 0f);
                }
                else
                {
                    humanPose.bodyPosition = new Vector3(0f, humanPose.bodyPosition.y, 0f);
                }
                humanPose.bodyRotation = Quaternion.identity;

                handler.SetHumanPose(ref humanPose);
            }
        }

        public static void MirrorPose(Animator animator, IList<Transform> allBonesForUndo)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;

            EnsureMuscleMaps();
            RecordBonesUndo(allBonesForUndo, "Mirror Pose");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);

                if (pose.muscles != null)
                {
                    foreach (var kvp in s_leftToRightMuscleMap)
                    {
                        int l = kvp.Key;
                        int r = kvp.Value;
                        if (l < pose.muscles.Length && r < pose.muscles.Length)
                        {
                            float tmp = pose.muscles[l];
                            pose.muscles[l] = pose.muscles[r];
                            pose.muscles[r] = tmp;
                        }
                    }

                    foreach (int c in s_centerMirrorMuscleIndices)
                    {
                        if (c < pose.muscles.Length)
                        {
                            pose.muscles[c] = -pose.muscles[c];
                        }
                    }
                }

                pose.bodyPosition = new Vector3(-pose.bodyPosition.x, pose.bodyPosition.y, pose.bodyPosition.z);
                Quaternion rot = pose.bodyRotation;
                pose.bodyRotation = new Quaternion(rot.x, -rot.y, -rot.z, rot.w);

                handler.SetHumanPose(ref pose);
            }
        }

        public static void CopySide(Animator animator, IList<Transform> allBonesForUndo, bool leftToRight)
        {
            if (animator == null || !animator.isHuman || animator.avatar == null) return;

            EnsureMuscleMaps();
            RecordBonesUndo(allBonesForUndo, leftToRight ? "Copy Left to Right" : "Copy Right to Left");

            using (var handler = new HumanPoseHandler(animator.avatar, animator.transform))
            {
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);

                if (pose.muscles != null)
                {
                    foreach (var kvp in s_leftToRightMuscleMap)
                    {
                        int l = kvp.Key;
                        int r = kvp.Value;
                        if (l < pose.muscles.Length && r < pose.muscles.Length)
                        {
                            if (leftToRight)
                                pose.muscles[r] = pose.muscles[l];
                            else
                                pose.muscles[l] = pose.muscles[r];
                        }
                    }
                }

                handler.SetHumanPose(ref pose);
            }
        }

        public static bool ExportPoseJson(Animator animator, IList<Transform> bones)
        {
            if (animator == null) return false;

            string defaultName = animator.gameObject.name + "_Pose";
            string path = EditorUtility.SaveFilePanel("Save Pose JSON", Application.dataPath, defaultName, "json");
            if (string.IsNullOrEmpty(path)) return false;

            PoseSnapshot snapshot = CaptureSnapshot(animator, bones);
            string json = JsonUtility.ToJson(snapshot, true);
            File.WriteAllText(path, json);
            AssetDatabase.Refresh();
            return true;
        }

        public static bool ImportPoseJson(Animator animator, IList<Transform> bones, bool crossAvatarHumanPose = false)
        {
            if (animator == null) return false;

            string path = EditorUtility.OpenFilePanel("Load Pose JSON", Application.dataPath, "json");
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

            string json = File.ReadAllText(path);
            PoseSnapshot snapshot = JsonUtility.FromJson<PoseSnapshot>(json);
            if (snapshot == null) return false;

            ApplySnapshot(animator, snapshot, bones, preferHumanPose: crossAvatarHumanPose, undoName: "Load Pose JSON");
            return true;
        }

        public static bool ExportAnimationClip(Animator animator, IList<Transform> bones)
        {
            if (animator == null || bones == null || bones.Count == 0) return false;

            string defaultName = animator.gameObject.name + "_Pose.anim";
            string assetPath = EditorUtility.SaveFilePanelInProject("Export Pose as AnimationClip", defaultName, "anim", "Choose a location in Assets to save the pose AnimationClip.");
            if (string.IsNullOrEmpty(assetPath)) return false;

            var clip = new AnimationClip
            {
                frameRate = 60f
            };

            Transform hips = animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
            var seen = new HashSet<Transform>();

            foreach (Transform bone in bones)
            {
                if (bone == null || !seen.Add(bone)) continue;
                string relPath = GetRelativePath(animator.transform, bone);
                if (string.IsNullOrEmpty(relPath)) continue;

                Quaternion rot = bone.localRotation;
                SetConstantCurve(clip, relPath, "m_LocalRotation.x", rot.x);
                SetConstantCurve(clip, relPath, "m_LocalRotation.y", rot.y);
                SetConstantCurve(clip, relPath, "m_LocalRotation.z", rot.z);
                SetConstantCurve(clip, relPath, "m_LocalRotation.w", rot.w);

                if (bone == hips || bone.parent == animator.transform)
                {
                    Vector3 pos = bone.localPosition;
                    SetConstantCurve(clip, relPath, "m_LocalPosition.x", pos.x);
                    SetConstantCurve(clip, relPath, "m_LocalPosition.y", pos.y);
                    SetConstantCurve(clip, relPath, "m_LocalPosition.z", pos.z);
                }
            }

            clip.EnsureQuaternionContinuity();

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
            return true;
        }

        public static bool ImportAnimationClip(Animator animator, AnimationClip clip, IList<Transform> allBonesForUndo)
        {
            if (animator == null || clip == null) return false;

            RecordBonesUndo(allBonesForUndo, "Import Pose from AnimationClip");

            // Sample at time 0
            clip.SampleAnimation(animator.gameObject, 0f);
            return true;
        }

        private static void SetConstantCurve(AnimationClip clip, string relativePath, string propertyName, float value)
        {
            var binding = EditorCurveBinding.FloatCurve(relativePath, typeof(Transform), propertyName);
            var curve = new AnimationCurve(new Keyframe(0f, value));
            AnimationUtility.SetEditorCurve(clip, binding, curve);
        }

        public static void RecordBonesUndo(IList<Transform> bones, string undoName)
        {
            if (bones == null || bones.Count == 0) return;
            var objs = new List<UnityEngine.Object>(bones.Count);
            foreach (Transform t in bones)
            {
                if (t != null) objs.Add(t);
            }
            if (objs.Count > 0)
            {
                Undo.RecordObjects(objs.ToArray(), undoName);
            }
        }
    }
}
