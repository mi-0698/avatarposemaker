using System.Collections.Generic;
using UnityEngine;

namespace AvatarPoseMaker
{
    public enum LookAtCameraSource
    {
        SceneViewCamera = 0,
        MainCamera = 1,
        CustomCamera = 2
    }

    public struct LookAtSettings
    {
        public float Weight;
        public bool IncludeEyes;
        public float HeadTiltDeg;

        public static LookAtSettings Default => new LookAtSettings
        {
            Weight = 1.0f,
            IncludeEyes = true,
            HeadTiltDeg = 0f
        };
    }

    /// <summary>
    /// Face-only camera LookAt solver (Neck + Head + optional Eyes).
    /// Leaves the torso, arms, and legs completely untouched, while clamping neck/head/eye
    /// rotations strictly within human anatomical limits.
    /// </summary>
    public class PoseLookAtSolver
    {
        private struct BoneBasis
        {
            public Transform Bone;
            public Vector3 LocalForward;
            public Vector3 LocalUp;
            public float BaseWeight;
            public float MaxYawDeg;
            public float MaxPitchDeg;
            public bool IsHeadBone;
        }

        private readonly List<BoneBasis> m_faceChain = new List<BoneBasis>();
        private readonly List<BoneBasis> m_eyes = new List<BoneBasis>();

        private readonly Dictionary<Transform, Quaternion> m_trackingBaseRotations = new Dictionary<Transform, Quaternion>();
        private bool m_hasTrackingBase;

        public bool IsInitialized => m_faceChain.Count > 0;

        /// <summary>
        /// Calibrates Neck, Head, and Eye forward/up vectors from the avatar's neutral pose.
        /// </summary>
        public void Initialize(Animator animator)
        {
            m_faceChain.Clear();
            m_eyes.Clear();
            ClearTrackingBase();

            if (animator == null || !animator.isHuman) return;

            Vector3 avatarForward = animator.transform.forward;
            Vector3 avatarUp = animator.transform.up;

            // Face-only chain: Neck -> Head
            TryAddBone(animator, HumanBodyBones.Neck, avatarForward, avatarUp, baseWeight: 0.35f, maxYaw: 28f, maxPitch: 20f, isHead: false);
            TryAddBone(animator, HumanBodyBones.Head, avatarForward, avatarUp, baseWeight: 1.00f, maxYaw: 48f, maxPitch: 32f, isHead: true);

            // Optional eye bones
            TryAddEye(animator, HumanBodyBones.LeftEye, avatarForward, avatarUp, maxYaw: 20f, maxPitch: 15f);
            TryAddEye(animator, HumanBodyBones.RightEye, avatarForward, avatarUp, maxYaw: 20f, maxPitch: 15f);
        }

        private void TryAddBone(
            Animator animator,
            HumanBodyBones hb,
            Vector3 avatarForward,
            Vector3 avatarUp,
            float baseWeight,
            float maxYaw,
            float maxPitch,
            bool isHead)
        {
            Transform t = animator.GetBoneTransform(hb);
            if (t == null) return;

            Quaternion invRot = Quaternion.Inverse(t.rotation);
            m_faceChain.Add(new BoneBasis
            {
                Bone = t,
                LocalForward = (invRot * avatarForward).normalized,
                LocalUp = (invRot * avatarUp).normalized,
                BaseWeight = baseWeight,
                MaxYawDeg = maxYaw,
                MaxPitchDeg = maxPitch,
                IsHeadBone = isHead
            });
        }

        private void TryAddEye(Animator animator, HumanBodyBones hb, Vector3 avatarForward, Vector3 avatarUp, float maxYaw, float maxPitch)
        {
            Transform t = animator.GetBoneTransform(hb);
            if (t == null) return;

            Quaternion invRot = Quaternion.Inverse(t.rotation);
            m_eyes.Add(new BoneBasis
            {
                Bone = t,
                LocalForward = (invRot * avatarForward).normalized,
                LocalUp = (invRot * avatarUp).normalized,
                BaseWeight = 1.0f,
                MaxYawDeg = maxYaw,
                MaxPitchDeg = maxPitch,
                IsHeadBone = false
            });
        }

        public void CaptureTrackingBase()
        {
            m_trackingBaseRotations.Clear();
            foreach (var b in m_faceChain)
            {
                if (b.Bone != null) m_trackingBaseRotations[b.Bone] = b.Bone.localRotation;
            }
            foreach (var e in m_eyes)
            {
                if (e.Bone != null) m_trackingBaseRotations[e.Bone] = e.Bone.localRotation;
            }
            m_hasTrackingBase = true;
        }

        public void ClearTrackingBase()
        {
            m_trackingBaseRotations.Clear();
            m_hasTrackingBase = false;
        }

        private void RestoreTrackingBaseIfAvailable()
        {
            if (!m_hasTrackingBase) return;
            foreach (var kvp in m_trackingBaseRotations)
            {
                if (kvp.Key != null)
                {
                    kvp.Key.localRotation = kvp.Value;
                }
            }
        }

        /// <summary>
        /// Aims only the face (Neck + Head + optional Eyes) toward targetWorldPos
        /// within strict human anatomical limits.
        /// </summary>
        public void ApplyLookAt(
            Animator animator,
            Vector3 targetWorldPos,
            LookAtSettings settings,
            bool useTrackingBase,
            PoseHumanLimits humanLimits = null,
            bool enforceHumanLimits = true,
            float humanLimitScale = 1.0f)
        {
            if (animator == null || !animator.isHuman) return;
            if (!IsInitialized) Initialize(animator);
            if (m_faceChain.Count == 0) return;

            if (useTrackingBase && m_hasTrackingBase)
            {
                RestoreTrackingBaseIfAvailable();
            }

            float overallWeight = Mathf.Clamp01(settings.Weight);
            if (overallWeight <= 1e-4f) return;

            Transform headBone = animator.GetBoneTransform(HumanBodyBones.Head);
            if (headBone == null) return;

            // Use the torso/avatar up as the roll reference so the head stays naturally aligned with the body
            Vector3 referenceUp = animator.transform.up;

            // 1. Rotate Neck then Head
            for (int i = 0; i < m_faceChain.Count; i++)
            {
                BoneBasis basis = m_faceChain[i];
                if (basis.Bone == null) continue;

                float effectiveWeight = basis.BaseWeight * overallWeight;
                if (effectiveWeight <= 1e-4f) continue;

                Vector3 toTarget = targetWorldPos - headBone.position;
                if (toTarget.sqrMagnitude < 1e-6f) continue;

                ApplyConstrainedBoneAim(
                    basis,
                    toTarget.normalized,
                    referenceUp,
                    effectiveWeight,
                    basis.IsHeadBone ? settings.HeadTiltDeg : 0f);
            }

            // 2. Optional eye contact
            if (settings.IncludeEyes && m_eyes.Count > 0)
            {
                Vector3 headUp = headBone.rotation * GetHeadUp();
                for (int i = 0; i < m_eyes.Count; i++)
                {
                    BoneBasis eye = m_eyes[i];
                    if (eye.Bone == null) continue;

                    Vector3 toTarget = targetWorldPos - eye.Bone.position;
                    if (toTarget.sqrMagnitude < 1e-6f) continue;

                    ApplyConstrainedBoneAim(eye, toTarget.normalized, headUp, overallWeight, 0f);
                }
            }

            // 3. Enforce human neck/head/eye muscle limits so the face never twists beyond human range
            if (enforceHumanLimits && humanLimits != null && humanLimits.IsValid)
            {
                humanLimits.ClampPose(JointLimitScope.HeadAndNeck, humanLimitScale, preserveHipsPosition: true);
            }
        }

        private Vector3 GetHeadUp()
        {
            for (int i = m_faceChain.Count - 1; i >= 0; i--)
            {
                if (m_faceChain[i].IsHeadBone)
                    return m_faceChain[i].LocalUp;
            }
            return Vector3.up;
        }

        private static void ApplyConstrainedBoneAim(
            BoneBasis basis,
            Vector3 desiredForward,
            Vector3 referenceUp,
            float weight,
            float headTiltDeg)
        {
            Transform bone = basis.Bone;
            Vector3 currentForward = (bone.rotation * basis.LocalForward).normalized;
            Vector3 currentUp = (bone.rotation * basis.LocalUp).normalized;
            Vector3 currentRight = Vector3.Cross(currentUp, currentForward);
            if (currentRight.sqrMagnitude < 1e-6f)
                currentRight = Vector3.Cross(referenceUp, currentForward);
            currentRight.Normalize();
            currentUp = Vector3.Cross(currentForward, currentRight).normalized;

            float localX = Vector3.Dot(desiredForward, currentRight);
            float localY = Vector3.Dot(desiredForward, currentUp);
            float localZ = Vector3.Dot(desiredForward, currentForward);

            float yawDeg = Mathf.Atan2(localX, Mathf.Max(localZ, -0.999f)) * Mathf.Rad2Deg;
            float horizMag = Mathf.Sqrt(localX * localX + localZ * localZ);
            float pitchDeg = -Mathf.Atan2(localY, Mathf.Max(horizMag, 1e-5f)) * Mathf.Rad2Deg;

            float clampedYaw = Mathf.Clamp(yawDeg, -basis.MaxYawDeg, basis.MaxYawDeg) * weight;
            float clampedPitch = Mathf.Clamp(pitchDeg, -basis.MaxPitchDeg, basis.MaxPitchDeg) * weight;

            Quaternion yawRot = Quaternion.AngleAxis(clampedYaw, currentUp);
            Vector3 yawedRight = yawRot * currentRight;
            Quaternion pitchRot = Quaternion.AngleAxis(clampedPitch, yawedRight);

            bone.rotation = (pitchRot * yawRot) * bone.rotation;

            if (basis.IsHeadBone)
            {
                Vector3 newForward = (bone.rotation * basis.LocalForward).normalized;
                Vector3 newUp = (bone.rotation * basis.LocalUp).normalized;

                Vector3 projectedRefUp = referenceUp - Vector3.Project(referenceUp, newForward);
                if (projectedRefUp.sqrMagnitude > 1e-5f)
                {
                    projectedRefUp.Normalize();
                    if (Mathf.Abs(headTiltDeg) > 0.01f)
                    {
                        projectedRefUp = Quaternion.AngleAxis(-headTiltDeg, newForward) * projectedRefUp;
                    }

                    float rollAngle = Vector3.SignedAngle(newUp, projectedRefUp, newForward);
                    Quaternion rollCorrection = Quaternion.AngleAxis(rollAngle * weight, newForward);
                    bone.rotation = rollCorrection * bone.rotation;
                }
            }
        }
    }
}
