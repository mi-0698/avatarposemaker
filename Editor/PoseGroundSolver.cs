using UnityEditor;
using UnityEngine;

namespace AvatarPoseMaker
{
    public enum GroundFootMode
    {
        LowestFoot = 0,
        LeftFoot = 1,
        RightFoot = 2,
        AverageFeet = 3
    }

    public enum GroundMoveTarget
    {
        AvatarRoot = 0,
        HipsBone = 1
    }

    /// <summary>
    /// Moves the avatar's body (Root or Hips) vertically so that the avatar's feet
    /// rest cleanly on the surface of a user-specified ground object.
    /// Supports Colliders (raycast onto slopes/stairs/props), Renderers (bounds top), and empty Transform markers.
    /// </summary>
    public static class PoseGroundSolver
    {
        /// <summary>
        /// Estimates the vertical distance from the lowest foot/toe bone to the actual shoe sole
        /// using the avatar's current initial/standing pose.
        /// </summary>
        public static float EstimateFootSoleOffset(Animator animator)
        {
            if (animator == null || !animator.isHuman) return 0f;

            if (!TryGetFootReferencePoint(animator, GroundFootMode.LowestFoot, out Vector3 footPoint))
                return 0f;

            // Compare foot bone Y against the avatar's standing floor (root Y or renderer bounds bottom)
            float floorY = animator.transform.position.y;

            var renderers = animator.GetComponentsInChildren<Renderer>(false);
            if (renderers.Length > 0)
            {
                float minBoundsY = float.PositiveInfinity;
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] is SkinnedMeshRenderer || renderers[i] is MeshRenderer)
                    {
                        if (renderers[i].bounds.min.y < minBoundsY)
                            minBoundsY = renderers[i].bounds.min.y;
                    }
                }
                if (!float.IsInfinity(minBoundsY))
                {
                    // Prefer the higher of rootY - 0.05 and minBoundsY to avoid long hair/accessories skewing the sole
                    if (Mathf.Abs(minBoundsY - floorY) < 0.25f)
                    {
                        floorY = minBoundsY;
                    }
                }
            }

            float offset = footPoint.y - floorY;
            return Mathf.Clamp(offset, 0f, 0.25f);
        }

        /// <summary>
        /// Computes the required vertical shift (deltaY) and moves either the Avatar Root or Hips
        /// so the foot sole touches the target ground object's surface.
        /// Returns true if the body was moved.
        /// </summary>
        public static bool SnapFeetToGround(
            Animator animator,
            GameObject groundObject,
            GroundFootMode footMode,
            GroundMoveTarget moveTarget,
            float soleOffset,
            PinState[] pins,
            bool recordUndo = true)
        {
            if (animator == null) return false;

            if (!TryGetFootReferencePoint(animator, footMode, out Vector3 footBonePos))
                return false;

            float currentSoleY = footBonePos.y - soleOffset;
            float targetSurfaceY = GetGroundSurfaceY(groundObject, footBonePos);
            float deltaY = targetSurfaceY - currentSoleY;

            if (Mathf.Abs(deltaY) < 1e-4f) return false;

            Transform transformToMove = animator.transform;
            if (moveTarget == GroundMoveTarget.HipsBone && animator.isHuman)
            {
                Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                if (hips != null) transformToMove = hips;
            }

            if (recordUndo)
            {
                Undo.RecordObject(transformToMove, "Ground Avatar Feet");
            }

            Vector3 pos = transformToMove.position;
            pos.y += deltaY;
            transformToMove.position = pos;

            // Shift any active pin positions by the same deltaY so pinned limbs stay consistent with the new body height
            if (pins != null)
            {
                for (int i = 0; i < pins.Length; i++)
                {
                    if (pins[i].IsPinned)
                    {
                        Vector3 p = pins[i].WorldPosition;
                        p.y += deltaY;
                        pins[i].WorldPosition = p;
                    }
                }
            }

            EditorUtility.SetDirty(transformToMove);
            return true;
        }

        /// <summary>
        /// Finds the reference foot world position based on the selected foot mode.
        /// </summary>
        public static bool TryGetFootReferencePoint(Animator animator, GroundFootMode mode, out Vector3 footPos)
        {
            footPos = Vector3.zero;
            if (animator == null) return false;

            if (!animator.isHuman)
            {
                // Fallback for generic avatars: use renderer bottom center
                var renderers = animator.GetComponentsInChildren<Renderer>(false);
                if (renderers.Length == 0)
                {
                    footPos = animator.transform.position;
                    return true;
                }
                Bounds combined = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++) combined.Encapsulate(renderers[i].bounds);
                footPos = new Vector3(combined.center.x, combined.min.y, combined.center.z);
                return true;
            }

            Transform lFoot = animator.GetBoneTransform(HumanBodyBones.LeftFoot);
            Transform rFoot = animator.GetBoneTransform(HumanBodyBones.RightFoot);
            Transform lToes = animator.GetBoneTransform(HumanBodyBones.LeftToes);
            Transform rToes = animator.GetBoneTransform(HumanBodyBones.RightToes);

            Vector3? leftLowest = GetLowerPoint(lFoot, lToes);
            Vector3? rightLowest = GetLowerPoint(rFoot, rToes);

            if (!leftLowest.HasValue && !rightLowest.HasValue) return false;

            switch (mode)
            {
                case GroundFootMode.LeftFoot:
                    footPos = leftLowest ?? rightLowest.Value;
                    return true;

                case GroundFootMode.RightFoot:
                    footPos = rightLowest ?? leftLowest.Value;
                    return true;

                case GroundFootMode.AverageFeet:
                    if (leftLowest.HasValue && rightLowest.HasValue)
                        footPos = (leftLowest.Value + rightLowest.Value) * 0.5f;
                    else
                        footPos = leftLowest ?? rightLowest.Value;
                    return true;

                case GroundFootMode.LowestFoot:
                default:
                    if (leftLowest.HasValue && rightLowest.HasValue)
                        footPos = leftLowest.Value.y <= rightLowest.Value.y ? leftLowest.Value : rightLowest.Value;
                    else
                        footPos = leftLowest ?? rightLowest.Value;
                    return true;
            }
        }

        private static Vector3? GetLowerPoint(Transform a, Transform b)
        {
            if (a == null && b == null) return null;
            if (a != null && b == null) return a.position;
            if (a == null) return b.position;
            return a.position.y <= b.position.y ? a.position : b.position;
        }

        /// <summary>
        /// Determines the surface Y height of groundObject directly under footWorldPos.
        /// Priority:
        /// 1. Raycast against Colliders on groundObject (and its children) -> accurate on slopes, stairs, props.
        /// 2. Top of combined Renderer bounds on groundObject -> works even without Colliders.
        /// 3. groundObject.transform.position.y -> works for empty marker GameObjects.
        /// 4. 0.0f if groundObject is null.
        /// </summary>
        public static float GetGroundSurfaceY(GameObject groundObject, Vector3 footWorldPos)
        {
            if (groundObject == null) return 0f;

            // 1. Try Colliders on groundObject and its children via downward raycast
            Collider[] colliders = groundObject.GetComponentsInChildren<Collider>(false);
            if (colliders.Length > 0)
            {
                float maxColliderTop = float.NegativeInfinity;
                for (int i = 0; i < colliders.Length; i++)
                {
                    if (colliders[i].enabled && colliders[i].bounds.max.y > maxColliderTop)
                        maxColliderTop = colliders[i].bounds.max.y;
                }

                float rayStartY = Mathf.Max(footWorldPos.y + 2.0f, (float.IsInfinity(maxColliderTop) ? footWorldPos.y : maxColliderTop) + 1.0f);
                Ray ray = new Ray(new Vector3(footWorldPos.x, rayStartY, footWorldPos.z), Vector3.down);
                float maxDist = 100f;

                bool hitAny = false;
                float bestHitY = float.NegativeInfinity;

                for (int i = 0; i < colliders.Length; i++)
                {
                    if (!colliders[i].enabled) continue;
                    if (colliders[i].Raycast(ray, out RaycastHit hit, maxDist))
                    {
                        if (!hitAny || hit.point.y > bestHitY)
                        {
                            bestHitY = hit.point.y;
                            hitAny = true;
                        }
                    }
                }

                if (hitAny)
                    return bestHitY;

                // If foot XZ is slightly outside collider footprint, fall back to collider top bounds
                if (!float.IsInfinity(maxColliderTop))
                    return maxColliderTop;
            }

            // 2. Try Renderer bounds top
            Renderer[] renderers = groundObject.GetComponentsInChildren<Renderer>(false);
            if (renderers.Length > 0)
            {
                float maxBoundsY = float.NegativeInfinity;
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i].enabled && renderers[i].bounds.max.y > maxBoundsY)
                        maxBoundsY = renderers[i].bounds.max.y;
                }
                if (!float.IsInfinity(maxBoundsY))
                    return maxBoundsY;
            }

            // 3. Fallback to Transform Y
            return groundObject.transform.position.y;
        }
    }
}
