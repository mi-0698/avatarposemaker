using System.Collections.Generic;
using UnityEngine;

namespace AvatarPoseMaker
{
    public enum IKPinTarget
    {
        LeftHand = 0,
        RightHand = 1,
        LeftFoot = 2,
        RightFoot = 3
    }

    public struct PinState
    {
        public bool IsPinned;
        public Vector3 WorldPosition;
        public Quaternion WorldRotation;
        public bool KeepRotation;
    }

    /// <summary>
    /// Joint-state-aware IK solver:
    /// - 2-Bone Analytic IK with torso/pelvis-relative anatomical pole inference & automatic clavicle (shoulder) assist
    /// - Constrained CCD IK that respects human joint limits during iterations so saturated joints delegate to parent bones
    /// - Limb Pinning with human joint limit enforcement
    /// </summary>
    public static class PoseIKSolver
    {
        /// <summary>
        /// High-level limb IK that inspects the limb's current joint state (extension ratio, torso orientation,
        /// existing bend angle), optionally assists with the shoulder/clavicle, solves 2-bone IK,
        /// and enforces human anatomical joint limits.
        /// </summary>
        public static void SolveLimbIK(
            Animator animator,
            IKPinTarget pinType,
            Vector3 targetPosition,
            float poleAngleOffsetDeg,
            bool preserveTipWorldRotation,
            PoseHumanLimits humanLimits,
            bool enforceHumanLimits,
            float humanLimitScale = 1.0f)
        {
            if (!TryGetLimbByPinTarget(animator, pinType, out Transform root, out Transform mid, out Transform tip, out bool isLeg))
                return;

            Quaternion originalTipRot = tip.rotation;

            // 1. For arms, inspect reach/elevation state and subtly assist with the shoulder (clavicle)
            if (!isLeg && animator.isHuman)
            {
                HumanBodyBones shoulderBone = (pinType == IKPinTarget.LeftHand)
                    ? HumanBodyBones.LeftShoulder
                    : HumanBodyBones.RightShoulder;
                Transform shoulder = animator.GetBoneTransform(shoulderBone);
                if (shoulder != null)
                {
                    ApplyShoulderAssist(shoulder, root, mid, tip, targetPosition);
                }
            }

            // 2. Infer natural anatomical pole direction from current torso/pelvis orientation & joint bend state
            Vector3 poleHint = GetNaturalLimbPoleDirection(animator, root, mid, tip, isLeg, pinType, targetPosition, poleAngleOffsetDeg);

            // 3. Solve 2-Bone Analytic IK
            SolveTwoBoneIK(root, mid, tip, targetPosition, poleHint, preserveTipWorldRotation);

            // 4. Enforce human anatomical joint limits for this limb
            if (enforceHumanLimits && humanLimits != null && humanLimits.IsValid)
            {
                JointLimitScope scope = PinTargetToLimitScope(pinType);
                humanLimits.ClampPose(scope, humanLimitScale, preserveHipsPosition: true);

                if (preserveTipWorldRotation)
                {
                    tip.rotation = originalTipRot;
                    humanLimits.ClampPose(scope, humanLimitScale, preserveHipsPosition: true);
                }
            }
        }

        /// <summary>
        /// Subtle clavicle/shoulder assist when the arm reaches far or upward, producing natural human shoulder motion.
        /// </summary>
        private static void ApplyShoulderAssist(Transform shoulder, Transform upperArm, Transform lowerArm, Transform hand, Vector3 targetPos)
        {
            float armLength = Vector3.Distance(upperArm.position, lowerArm.position) + Vector3.Distance(lowerArm.position, hand.position);
            if (armLength < 1e-4f) return;

            Vector3 shoulderToUpper = upperArm.position - shoulder.position;
            Vector3 shoulderToTarget = targetPos - shoulder.position;
            if (shoulderToUpper.sqrMagnitude < 1e-6f || shoulderToTarget.sqrMagnitude < 1e-6f) return;

            float distToTarget = Vector3.Distance(upperArm.position, targetPos);
            float reachRatio = Mathf.Clamp01((distToTarget / armLength - 0.55f) / 0.45f);
            if (reachRatio <= 0.01f) return;

            Quaternion fullDelta = Quaternion.FromToRotation(shoulderToUpper.normalized, shoulderToTarget.normalized);
            fullDelta.ToAngleAxis(out float angleDeg, out Vector3 axis);
            if (angleDeg > 180f) angleDeg -= 360f;

            // Keep shoulder assist gentle and within natural clavicle motion
            float clampedAngle = Mathf.Clamp(angleDeg * 0.22f * reachRatio, -16f, 16f);
            if (Mathf.Abs(clampedAngle) > 0.05f && axis.sqrMagnitude > 1e-6f)
            {
                shoulder.rotation = Quaternion.AngleAxis(clampedAngle, axis.normalized) * shoulder.rotation;
            }
        }

        /// <summary>
        /// Solves 2-bone IK (e.g., UpperArm -> LowerArm -> Hand, or UpperLeg -> LowerLeg -> Foot)
        /// without assuming any specific local bone axis orientation.
        /// </summary>
        public static void SolveTwoBoneIK(
            Transform root,
            Transform mid,
            Transform tip,
            Vector3 targetPosition,
            Vector3 poleHintDirection,
            bool preserveTipWorldRotation = true)
        {
            if (root == null || mid == null || tip == null) return;

            Quaternion originalTipRot = tip.rotation;

            Vector3 rootPos = root.position;
            Vector3 midPos = mid.position;
            Vector3 tipPos = tip.position;

            float upperLen = Vector3.Distance(rootPos, midPos);
            float lowerLen = Vector3.Distance(midPos, tipPos);

            if (upperLen < 1e-5f || lowerLen < 1e-5f) return;

            Vector3 toTarget = targetPosition - rootPos;
            float targetDist = toTarget.magnitude;
            if (targetDist < 1e-5f) return;

            // Prevent complete straight singularity (0.995 max) and self-collapse
            float minDist = Mathf.Abs(upperLen - lowerLen) + 0.015f;
            float maxDist = (upperLen + lowerLen) * 0.995f;
            float clampedDist = Mathf.Clamp(targetDist, minDist, maxDist);

            Vector3 targetDir = toTarget / targetDist;

            // Determine bend plane normal from poleHintDirection (projected perpendicular to targetDir)
            Vector3 bendDir = poleHintDirection - Vector3.Project(poleHintDirection, targetDir);
            if (bendDir.sqrMagnitude < 1e-6f)
            {
                Vector3 currentRootToTip = tipPos - rootPos;
                Vector3 currentMidOffset = (midPos - rootPos) - Vector3.Project(midPos - rootPos, currentRootToTip.sqrMagnitude > 1e-6f ? currentRootToTip.normalized : targetDir);
                bendDir = currentMidOffset - Vector3.Project(currentMidOffset, targetDir);
                if (bendDir.sqrMagnitude < 1e-6f)
                {
                    bendDir = Vector3.Cross(targetDir, Vector3.up);
                    if (bendDir.sqrMagnitude < 1e-6f)
                        bendDir = Vector3.Cross(targetDir, Vector3.right);
                }
            }
            bendDir.Normalize();

            // Law of cosines for angle at root between targetDir and desired upper bone direction
            float cosAngle = (upperLen * upperLen + clampedDist * clampedDist - lowerLen * lowerLen) / (2f * upperLen * clampedDist);
            cosAngle = Mathf.Clamp(cosAngle, -1f, 1f);
            float angleRad = Mathf.Acos(cosAngle);

            Vector3 desiredUpperDir = (targetDir * Mathf.Cos(angleRad) + bendDir * Mathf.Sin(angleRad)).normalized;
            Vector3 currentUpperDir = (mid.position - root.position).normalized;

            Quaternion rootDelta = Quaternion.FromToRotation(currentUpperDir, desiredUpperDir);
            root.rotation = rootDelta * root.rotation;

            // Update lower bone to point from new mid position to target
            Vector3 newMidPos = mid.position;
            Vector3 currentLowerDir = (tip.position - newMidPos).normalized;
            Vector3 desiredLowerDir = (targetPosition - newMidPos);
            if (desiredLowerDir.sqrMagnitude > 1e-8f)
            {
                desiredLowerDir.Normalize();
                Quaternion midDelta = Quaternion.FromToRotation(currentLowerDir, desiredLowerDir);
                mid.rotation = midDelta * mid.rotation;
            }

            if (preserveTipWorldRotation)
            {
                tip.rotation = originalTipRot;
            }
        }

        /// <summary>
        /// Infers a natural anatomical pole direction from the current joint state:
        /// uses the current Chest/Hips orientation, left/right outward bias for elbows,
        /// and blends smoothly with the existing bend angle when the joint is already flexed.
        /// </summary>
        public static Vector3 GetNaturalLimbPoleDirection(
            Animator animator,
            Transform root,
            Transform mid,
            Transform tip,
            bool isLeg,
            IKPinTarget pinType,
            Vector3 targetPosition,
            float poleAngleOffsetDeg = 0f)
        {
            // Reference body frame (Chest for arms, Hips for legs) so torso/hip twists are respected
            Transform refBody = null;
            if (animator != null && animator.isHuman)
            {
                refBody = isLeg
                    ? animator.GetBoneTransform(HumanBodyBones.Hips)
                    : (animator.GetBoneTransform(HumanBodyBones.UpperChest)
                       ?? animator.GetBoneTransform(HumanBodyBones.Chest)
                       ?? animator.GetBoneTransform(HumanBodyBones.Hips));
            }

            Vector3 bodyForward = animator != null ? animator.transform.forward : Vector3.forward;
            Vector3 bodyRight = animator != null ? animator.transform.right : Vector3.right;
            Vector3 bodyUp = animator != null ? animator.transform.up : Vector3.up;

            // Derive body facing from left/right shoulder or hip vector for rig-axis independence
            if (animator != null && animator.isHuman)
            {
                Transform lRef = isLeg
                    ? animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg)
                    : animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                Transform rRef = isLeg
                    ? animator.GetBoneTransform(HumanBodyBones.RightUpperLeg)
                    : animator.GetBoneTransform(HumanBodyBones.RightUpperArm);

                if (lRef != null && rRef != null)
                {
                    Vector3 lToR = rRef.position - lRef.position;
                    if (lToR.sqrMagnitude > 1e-6f)
                    {
                        bodyRight = lToR.normalized;
                        Vector3 upAxis = refBody != null ? (animator.transform.up) : Vector3.up;
                        Vector3 computedForward = Vector3.Cross(bodyRight, upAxis);
                        if (computedForward.sqrMagnitude > 1e-6f)
                        {
                            bodyForward = computedForward.normalized;
                            bodyUp = Vector3.Cross(bodyForward, bodyRight).normalized;
                        }
                    }
                }
            }

            Vector3 anatomicalHint;
            if (isLeg)
            {
                // Knees naturally point forward and very slightly outward
                float sideSign = (pinType == IKPinTarget.RightFoot) ? 1f : -1f;
                anatomicalHint = (bodyForward + bodyRight * (sideSign * 0.12f)).normalized;
            }
            else
            {
                // Elbows naturally point backward, slightly downward and outward
                float sideSign = (pinType == IKPinTarget.RightHand) ? 1f : -1f;
                anatomicalHint = (-bodyForward - bodyUp * 0.35f + bodyRight * (sideSign * 0.35f)).normalized;
            }

            Vector3 rootToTip = tip.position - root.position;
            Vector3 rootToTarget = targetPosition - root.position;
            Vector3 axisDir = rootToTarget.sqrMagnitude > 1e-6f ? rootToTarget.normalized : (rootToTip.sqrMagnitude > 1e-6f ? rootToTip.normalized : bodyForward);

            Vector3 hint = anatomicalHint;

            // Inspect current joint flexion: if already bent (> ~12 deg), blend with current bend direction
            // so dragging feels continuous and never snaps to an opposite side
            if (rootToTip.sqrMagnitude > 1e-6f)
            {
                Vector3 currentDir = rootToTip.normalized;
                Vector3 currentBend = (mid.position - root.position) - Vector3.Project(mid.position - root.position, currentDir);
                float upperLen = Vector3.Distance(root.position, mid.position);
                float bendRatio = upperLen > 1e-4f ? (currentBend.magnitude / upperLen) : 0f;

                if (bendRatio > 0.12f)
                {
                    float blend = Mathf.Clamp01((bendRatio - 0.12f) / 0.25f) * 0.65f;
                    // Only blend if current bend is not pointing opposite to anatomical direction (avoids locking into reverse bend)
                    if (Vector3.Dot(currentBend.normalized, anatomicalHint) > -0.35f)
                    {
                        hint = Vector3.Slerp(anatomicalHint, currentBend.normalized, blend).normalized;
                    }
                }
            }

            if (Mathf.Abs(poleAngleOffsetDeg) > 0.01f)
            {
                hint = Quaternion.AngleAxis(poleAngleOffsetDeg, axisDir) * hint;
            }

            return hint;
        }

        /// <summary>
        /// Constrained multi-bone CCD IK for pulling any arbitrary bone along its parent chain.
        /// Enforces human joint limits during iterations so saturated joints naturally pass remaining motion to parent bones.
        /// </summary>
        public static void SolveCCDIK(
            Transform tip,
            List<Transform> chain,
            Vector3 targetPosition,
            int iterations = 16,
            float damping = 0.65f,
            bool preserveTipWorldRotation = true,
            PoseHumanLimits humanLimits = null,
            bool enforceHumanLimits = true,
            float humanLimitScale = 1.0f)
        {
            if (tip == null || chain == null || chain.Count == 0) return;

            Quaternion originalTipRot = tip.rotation;
            bool useLimits = enforceHumanLimits && humanLimits != null && humanLimits.IsValid;

            for (int iter = 0; iter < iterations; iter++)
            {
                if ((tip.position - targetPosition).sqrMagnitude < 1e-6f)
                    break;

                for (int i = 0; i < chain.Count; i++)
                {
                    Transform bone = chain[i];
                    if (bone == null) continue;

                    Vector3 toTip = tip.position - bone.position;
                    Vector3 toTarget = targetPosition - bone.position;

                    if (toTip.sqrMagnitude < 1e-8f || toTarget.sqrMagnitude < 1e-8f)
                        continue;

                    Quaternion delta = Quaternion.FromToRotation(toTip.normalized, toTarget.normalized);
                    float weight = Mathf.Clamp01(damping);
                    Quaternion dampedDelta = Quaternion.Slerp(Quaternion.identity, delta, weight);
                    bone.rotation = dampedDelta * bone.rotation;
                }

                // Periodically project back onto human joint limits so saturated joints delegate to parents
                if (useLimits && (iter % 3 == 2 || iter == iterations - 1))
                {
                    humanLimits.EnforceStrictHumanLimits(humanLimitScale, preserveHipsTransform: true);
                }
            }

            if (preserveTipWorldRotation)
            {
                tip.rotation = originalTipRot;
                if (useLimits)
                {
                    humanLimits.EnforceStrictHumanLimits(humanLimitScale, preserveHipsTransform: true);
                }
            }
        }

        /// <summary>
        /// Collects parent bones up to chainLength without crossing stopAtTransform (usually Hips or Avatar root).
        /// Returns bones ordered from closest parent to furthest parent.
        /// </summary>
        public static List<Transform> BuildChain(Transform tip, int chainLength, Transform stopAtTransform)
        {
            var chain = new List<Transform>();
            if (tip == null || chainLength <= 0) return chain;

            Transform current = tip.parent;
            while (current != null && chain.Count < chainLength)
            {
                chain.Add(current);
                if (current == stopAtTransform)
                    break;
                current = current.parent;
            }
            return chain;
        }

        public static JointLimitScope PinTargetToLimitScope(IKPinTarget pinType)
        {
            switch (pinType)
            {
                case IKPinTarget.LeftHand: return JointLimitScope.LeftArm;
                case IKPinTarget.RightHand: return JointLimitScope.RightArm;
                case IKPinTarget.LeftFoot: return JointLimitScope.LeftLeg;
                case IKPinTarget.RightFoot: return JointLimitScope.RightLeg;
                default: return JointLimitScope.All;
            }
        }

        /// <summary>
        /// Returns the 2-bone limb triplet (root, mid, tip) if the given transform is a standard Humanoid hand or foot.
        /// </summary>
        public static bool TryGetLimbTriplet(
            Animator animator,
            Transform selectedBone,
            out Transform root,
            out Transform mid,
            out Transform tip,
            out bool isLeg,
            out IKPinTarget pinType)
        {
            root = null;
            mid = null;
            tip = null;
            isLeg = false;
            pinType = IKPinTarget.LeftHand;

            if (animator == null || !animator.isHuman || selectedBone == null)
                return false;

            if (selectedBone == animator.GetBoneTransform(HumanBodyBones.LeftHand))
            {
                root = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                mid = animator.GetBoneTransform(HumanBodyBones.LeftLowerArm);
                tip = selectedBone;
                isLeg = false;
                pinType = IKPinTarget.LeftHand;
                return root != null && mid != null;
            }
            if (selectedBone == animator.GetBoneTransform(HumanBodyBones.RightHand))
            {
                root = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
                mid = animator.GetBoneTransform(HumanBodyBones.RightLowerArm);
                tip = selectedBone;
                isLeg = false;
                pinType = IKPinTarget.RightHand;
                return root != null && mid != null;
            }
            if (selectedBone == animator.GetBoneTransform(HumanBodyBones.LeftFoot))
            {
                root = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
                mid = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
                tip = selectedBone;
                isLeg = true;
                pinType = IKPinTarget.LeftFoot;
                return root != null && mid != null;
            }
            if (selectedBone == animator.GetBoneTransform(HumanBodyBones.RightFoot))
            {
                root = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
                mid = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
                tip = selectedBone;
                isLeg = true;
                pinType = IKPinTarget.RightFoot;
                return root != null && mid != null;
            }

            return false;
        }

        public static bool TryGetLimbByPinTarget(
            Animator animator,
            IKPinTarget pinTarget,
            out Transform root,
            out Transform mid,
            out Transform tip,
            out bool isLeg)
        {
            root = null;
            mid = null;
            tip = null;
            isLeg = false;

            if (animator == null || !animator.isHuman) return false;

            switch (pinTarget)
            {
                case IKPinTarget.LeftHand:
                    root = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                    mid = animator.GetBoneTransform(HumanBodyBones.LeftLowerArm);
                    tip = animator.GetBoneTransform(HumanBodyBones.LeftHand);
                    isLeg = false;
                    break;
                case IKPinTarget.RightHand:
                    root = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
                    mid = animator.GetBoneTransform(HumanBodyBones.RightLowerArm);
                    tip = animator.GetBoneTransform(HumanBodyBones.RightHand);
                    isLeg = false;
                    break;
                case IKPinTarget.LeftFoot:
                    root = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
                    mid = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
                    tip = animator.GetBoneTransform(HumanBodyBones.LeftFoot);
                    isLeg = true;
                    break;
                case IKPinTarget.RightFoot:
                    root = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
                    mid = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
                    tip = animator.GetBoneTransform(HumanBodyBones.RightFoot);
                    isLeg = true;
                    break;
            }

            return root != null && mid != null && tip != null;
        }

        /// <summary>
        /// Applies all active pinned limbs (except the currently dragged limb if any),
        /// respecting human joint limits.
        /// </summary>
        public static void ApplyPins(
            Animator animator,
            PinState[] pins,
            Transform excludedTip = null,
            float[] poleOffsets = null,
            PoseHumanLimits humanLimits = null,
            bool enforceHumanLimits = true,
            float humanLimitScale = 1.0f)
        {
            if (animator == null || !animator.isHuman || pins == null) return;

            for (int i = 0; i < pins.Length && i < 4; i++)
            {
                if (!pins[i].IsPinned) continue;

                IKPinTarget target = (IKPinTarget)i;
                if (TryGetLimbByPinTarget(animator, target, out Transform root, out Transform mid, out Transform tip, out bool isLeg))
                {
                    if (tip == excludedTip) continue;

                    float poleOffset = (poleOffsets != null && i < poleOffsets.Length) ? poleOffsets[i] : 0f;
                    Vector3 hint = GetNaturalLimbPoleDirection(animator, root, mid, tip, isLeg, target, pins[i].WorldPosition, poleOffset);
                    SolveTwoBoneIK(root, mid, tip, pins[i].WorldPosition, hint, preserveTipWorldRotation: false);

                    if (pins[i].KeepRotation)
                    {
                        tip.rotation = pins[i].WorldRotation;
                    }

                    if (enforceHumanLimits && humanLimits != null && humanLimits.IsValid)
                    {
                        humanLimits.ClampPose(PinTargetToLimitScope(target), humanLimitScale, preserveHipsPosition: true);
                    }
                }
            }
        }
    }
}
