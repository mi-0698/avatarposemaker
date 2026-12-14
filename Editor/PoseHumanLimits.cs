using System;
using System.Collections.Generic;
using UnityEngine;

namespace AvatarPoseMaker
{
    public enum JointLimitScope
    {
        All,
        HeadAndNeck,
        LeftArm,
        RightArm,
        LeftLeg,
        RightLeg,
        UpperBody
    }

    /// <summary>
    /// Enforces realistic human anatomical joint limits using Unity's Humanoid Muscle system.
    /// Automatically prevents hyperextension (reverse elbows/knees), unnatural twisting, and dislocation
    /// regardless of the avatar's bone axis conventions.
    /// </summary>
    public class PoseHumanLimits : IDisposable
    {
        private Animator m_animator;
        private HumanPoseHandler m_poseHandler;
        private HumanPose m_cachedPose;

        private static Dictionary<JointLimitScope, int[]> s_scopeMuscleIndices;
        private static HashSet<int> s_hingeStretchIndices;

        public bool IsValid => m_poseHandler != null && m_animator != null && m_animator.isHuman;

        public void Initialize(Animator animator)
        {
            Dispose();
            m_animator = animator;

            if (m_animator != null && m_animator.isHuman && m_animator.avatar != null)
            {
                m_poseHandler = new HumanPoseHandler(m_animator.avatar, m_animator.transform);
                EnsureMuscleIndices();
            }
        }

        public void Dispose()
        {
            if (m_poseHandler != null)
            {
                m_poseHandler.Dispose();
                m_poseHandler = null;
            }
            m_animator = null;
        }

        /// <summary>
        /// Clamps the avatar's Humanoid muscles within human anatomical ranges [-limitScale, +limitScale].
        /// Preserves Hips world position so clamping never shifts the avatar's root placement.
        /// </summary>
        public void ClampPose(JointLimitScope scope = JointLimitScope.All, float limitScale = 1.0f, bool preserveHipsPosition = true)
        {
            if (!IsValid) return;

            Transform hips = m_animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 savedHipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion savedHipsRot = hips != null ? hips.rotation : Quaternion.identity;

            m_poseHandler.GetHumanPose(ref m_cachedPose);
            if (m_cachedPose.muscles == null || m_cachedPose.muscles.Length == 0) return;

            float maxRange = Mathf.Clamp(limitScale, 0.5f, 1.15f);
            bool modified = false;

            if (scope == JointLimitScope.All)
            {
                for (int i = 0; i < m_cachedPose.muscles.Length; i++)
                {
                    float clamped = ClampSingleMuscle(i, m_cachedPose.muscles[i], maxRange);
                    if (Mathf.Abs(clamped - m_cachedPose.muscles[i]) > 1e-4f)
                    {
                        m_cachedPose.muscles[i] = clamped;
                        modified = true;
                    }
                }
            }
            else if (s_scopeMuscleIndices != null && s_scopeMuscleIndices.TryGetValue(scope, out int[] indices))
            {
                for (int k = 0; k < indices.Length; k++)
                {
                    int idx = indices[k];
                    if (idx < 0 || idx >= m_cachedPose.muscles.Length) continue;

                    float clamped = ClampSingleMuscle(idx, m_cachedPose.muscles[idx], maxRange);
                    if (Mathf.Abs(clamped - m_cachedPose.muscles[idx]) > 1e-4f)
                    {
                        m_cachedPose.muscles[idx] = clamped;
                        modified = true;
                    }
                }
            }

            // Always apply SetHumanPose when scope is targeted or modified so non-anatomical
            // off-axis rotations (e.g. sideways elbow/knee bend) are projected back onto valid human DOFs.
            if (modified || scope != JointLimitScope.All)
            {
                m_poseHandler.SetHumanPose(ref m_cachedPose);

                if (preserveHipsPosition && hips != null)
                {
                    hips.position = savedHipsPos;
                    if (scope != JointLimitScope.All && scope != JointLimitScope.UpperBody)
                    {
                        hips.rotation = savedHipsRot;
                    }
                }
            }
        }

        /// <summary>
        /// Projects all Humanoid bones onto strictly valid human DOFs and clamps every muscle.
        /// Used after IK/FK manipulation to eliminate sideways hinge bending and over-rotation.
        /// </summary>
        public void EnforceStrictHumanLimits(float limitScale = 1.0f, bool preserveHipsTransform = true)
        {
            if (!IsValid) return;

            Transform hips = m_animator.GetBoneTransform(HumanBodyBones.Hips);
            Vector3 savedHipsPos = hips != null ? hips.position : Vector3.zero;
            Quaternion savedHipsRot = hips != null ? hips.rotation : Quaternion.identity;

            m_poseHandler.GetHumanPose(ref m_cachedPose);
            if (m_cachedPose.muscles == null || m_cachedPose.muscles.Length == 0) return;

            float maxRange = Mathf.Clamp(limitScale, 0.5f, 1.15f);
            for (int i = 0; i < m_cachedPose.muscles.Length; i++)
            {
                m_cachedPose.muscles[i] = ClampSingleMuscle(i, m_cachedPose.muscles[i], maxRange);
            }

            m_poseHandler.SetHumanPose(ref m_cachedPose);

            if (preserveHipsTransform && hips != null)
            {
                hips.position = savedHipsPos;
                hips.rotation = savedHipsRot;
            }
        }

        private static float ClampSingleMuscle(int index, float value, float maxRange)
        {
            // Elbows and knees must NEVER hyperextend past straight (+1.0), even if limitScale > 1.0
            if (s_hingeStretchIndices != null && s_hingeStretchIndices.Contains(index))
            {
                return Mathf.Clamp(value, -maxRange, Mathf.Min(0.98f, maxRange));
            }
            return Mathf.Clamp(value, -maxRange, maxRange);
        }

        private static void EnsureMuscleIndices()
        {
            if (s_scopeMuscleIndices != null) return;

            s_scopeMuscleIndices = new Dictionary<JointLimitScope, int[]>();
            s_hingeStretchIndices = new HashSet<int>();

            var headNeck = new List<int>();
            var leftArm = new List<int>();
            var rightArm = new List<int>();
            var leftLeg = new List<int>();
            var rightLeg = new List<int>();
            var upperBody = new List<int>();

            string[] names = HumanTrait.MuscleName;
            for (int i = 0; i < names.Length; i++)
            {
                string n = names[i];

                if (n.IndexOf("Forearm Stretch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Lower Leg Stretch", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    s_hingeStretchIndices.Add(i);
                }

                if (n.StartsWith("Neck ", StringComparison.Ordinal) ||
                    n.StartsWith("Head ", StringComparison.Ordinal) ||
                    n.IndexOf("Eye ", StringComparison.Ordinal) >= 0)
                {
                    headNeck.Add(i);
                    upperBody.Add(i);
                }
                else if (n.StartsWith("Spine ", StringComparison.Ordinal) ||
                         n.StartsWith("Chest ", StringComparison.Ordinal) ||
                         n.StartsWith("UpperChest ", StringComparison.Ordinal))
                {
                    upperBody.Add(i);
                }
                else if (n.StartsWith("Left Shoulder", StringComparison.Ordinal) ||
                         n.StartsWith("Left Arm", StringComparison.Ordinal) ||
                         n.StartsWith("Left Forearm", StringComparison.Ordinal) ||
                         n.StartsWith("Left Hand", StringComparison.Ordinal) ||
                         n.StartsWith("LeftHand.", StringComparison.Ordinal))
                {
                    leftArm.Add(i);
                }
                else if (n.StartsWith("Right Shoulder", StringComparison.Ordinal) ||
                         n.StartsWith("Right Arm", StringComparison.Ordinal) ||
                         n.StartsWith("Right Forearm", StringComparison.Ordinal) ||
                         n.StartsWith("Right Hand", StringComparison.Ordinal) ||
                         n.StartsWith("RightHand.", StringComparison.Ordinal))
                {
                    rightArm.Add(i);
                }
                else if (n.StartsWith("Left Upper Leg", StringComparison.Ordinal) ||
                         n.StartsWith("Left Lower Leg", StringComparison.Ordinal) ||
                         n.StartsWith("Left Foot", StringComparison.Ordinal) ||
                         n.StartsWith("Left Toes", StringComparison.Ordinal))
                {
                    leftLeg.Add(i);
                }
                else if (n.StartsWith("Right Upper Leg", StringComparison.Ordinal) ||
                         n.StartsWith("Right Lower Leg", StringComparison.Ordinal) ||
                         n.StartsWith("Right Foot", StringComparison.Ordinal) ||
                         n.StartsWith("Right Toes", StringComparison.Ordinal))
                {
                    rightLeg.Add(i);
                }
            }

            s_scopeMuscleIndices[JointLimitScope.HeadAndNeck] = headNeck.ToArray();
            s_scopeMuscleIndices[JointLimitScope.LeftArm] = leftArm.ToArray();
            s_scopeMuscleIndices[JointLimitScope.RightArm] = rightArm.ToArray();
            s_scopeMuscleIndices[JointLimitScope.LeftLeg] = leftLeg.ToArray();
            s_scopeMuscleIndices[JointLimitScope.RightLeg] = rightLeg.ToArray();
            s_scopeMuscleIndices[JointLimitScope.UpperBody] = upperBody.ToArray();
        }
    }
}
