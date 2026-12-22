using System;
using UnityEngine;

namespace GameObjectOps
{
    public interface IHierarchyHost : IDisposable
    {
        string KindName { get; }
        bool SupportsRollback { get; }
        GameObject AcquireRoot(bool createIfMissing, string defaultRootName);
        GameObject CreateChild(GameObject parent, string name, PrimitiveType? primitive);
        Component AddComponent(GameObject target, Type componentType);
        void RecordMutation(UnityEngine.Object target, string label);
        void SetParent(Transform child, Transform newParent, int siblingIndex);
        void DestroyObject(UnityEngine.Object target);
        void Commit();
        void Rollback();
    }

    public sealed class PrefabInstanceLockedException : InvalidOperationException
    {
        public PrefabInstanceLockedException(string message) : base(message) { }
    }

    internal static class PrefabInstanceGuard
    {
        public static void EnsureStructuralChangeAllowed(GameObject target, string actionName)
        {
            if (target == null)
                return;

            if (UnityEditor.PrefabUtility.IsPartOfPrefabInstance(target)
                && !UnityEditor.PrefabUtility.IsAnyPrefabInstanceRoot(target)
                && !UnityEditor.PrefabUtility.IsAddedGameObjectOverride(target))
            {
                var nearestRoot = UnityEditor.PrefabUtility.GetNearestPrefabInstanceRoot(target);
                var assetPath = nearestRoot != null
                    ? UnityEditor.PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(nearestRoot)
                    : string.Empty;
                throw new PrefabInstanceLockedException(
                    $"Cannot '{actionName}' internal child '{target.name}' of unpacked Prefab instance '{nearestRoot?.name}' ({assetPath}). Unpack the instance first ('enops prefab unpack') or patch the source prefab asset directly.");
            }
        }
    }
}
